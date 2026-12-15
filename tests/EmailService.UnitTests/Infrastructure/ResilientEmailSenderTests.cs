using EmailService.Application.Abstractions.EmailSending;
using EmailService.Infrastructure.EmailSending;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EmailService.UnitTests.Infrastructure;

public class ResilientEmailSenderTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
    private readonly ScriptedSender _inner = new();

    private ResilientEmailSender Sender(int maxSendsPerSecond = 0, int queueLimit = 0) => new(_inner,
        new EmailSendingResilienceOptions
        {
            FailureRatio = 0.5,
            MinimumThroughput = 4,
            SamplingDuration = TimeSpan.FromSeconds(30),
            BreakDuration = TimeSpan.FromSeconds(30),
            MaxSendsPerSecond = maxSendsPerSecond,
            RateLimitQueueLimit = queueLimit
        },
        _clock, NullLogger<ResilientEmailSender>.Instance);

    private static EmailMessage Message() => new(Guid.NewGuid(), "a@example.com", "Assunto", "Corpo", false);

    private static async Task SendManyAsync(ResilientEmailSender sender, int count)
    {
        for (var i = 0; i < count; i++)
            await sender.SendAsync(Message(), CancellationToken.None);
    }

    [Fact]
    public async Task HealthyProvider_PassesThrough()
    {
        var sender = Sender();

        var result = await sender.SendAsync(Message(), CancellationToken.None);

        Assert.Equal(EmailSendStatus.Success, result.Status);
        Assert.Equal(1, _inner.Calls);
        Assert.Null(sender.RetryAfter);
    }

    [Theory]
    [InlineData(EmailSendStatus.TransientError)]
    [InlineData(EmailSendStatus.Ambiguous)]
    public async Task ProviderFailures_OpenTheCircuit(EmailSendStatus failure)
    {
        var sender = Sender();
        _inner.Next = new EmailSendResult(failure, Error: "fora do ar");

        await SendManyAsync(sender, 4); // MinimumThroughput 4, 100% de falha

        Assert.Equal(TimeSpan.FromSeconds(30), sender.RetryAfter);

        // Aberto: nem chama o provedor.
        var blocked = await sender.SendAsync(Message(), CancellationToken.None);
        Assert.Equal(EmailSendStatus.TransientError, blocked.Status);
        Assert.Contains("Circuito aberto", blocked.Error);
        Assert.Equal(4, _inner.Calls);
    }

    [Fact]
    public async Task PermanentErrors_DoNotOpenTheCircuit()
    {
        // 550 é culpa do e-mail (destinatário), não do provedor.
        var sender = Sender();
        _inner.Next = new EmailSendResult(EmailSendStatus.PermanentError, SmtpStatusCode: 550, Error: "não existe");

        await SendManyAsync(sender, 10);

        Assert.Null(sender.RetryAfter);
        Assert.Equal(10, _inner.Calls);
    }

    [Fact]
    public async Task RetryAfter_CountsDown_AndReleasesAProbeWhenTheBreakEnds()
    {
        var sender = Sender();
        _inner.Next = new EmailSendResult(EmailSendStatus.TransientError, Error: "fora do ar");
        await SendManyAsync(sender, 4);

        _clock.Advance(TimeSpan.FromSeconds(20));
        Assert.Equal(TimeSpan.FromSeconds(10), sender.RetryAfter);

        // Fim do bloqueio: a consulta libera, senão ninguém chamaria o pipeline
        // e o circuito nunca passaria a meio aberto.
        _clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(sender.RetryAfter);

        // O envio de teste funciona: o circuito fecha.
        _inner.Next = EmailSendResult.Success("prov-1");
        Assert.Equal(EmailSendStatus.Success, (await sender.SendAsync(Message(), CancellationToken.None)).Status);
        Assert.Null(sender.RetryAfter);
        Assert.Equal(5, _inner.Calls);
    }

    [Fact]
    public async Task FailedProbe_OpensTheCircuitAgain()
    {
        var sender = Sender();
        _inner.Next = new EmailSendResult(EmailSendStatus.TransientError, Error: "fora do ar");
        await SendManyAsync(sender, 4);
        _clock.Advance(TimeSpan.FromSeconds(30));

        await sender.SendAsync(Message(), CancellationToken.None); // teste falha

        Assert.Equal(TimeSpan.FromSeconds(30), sender.RetryAfter);
    }

    [Fact]
    public async Task RateLimit_RejectsBeyondTheLimit_WithoutCallingTheProvider()
    {
        var sender = Sender(maxSendsPerSecond: 2, queueLimit: 0);

        var results = new List<EmailSendResult>();
        for (var i = 0; i < 3; i++)
            results.Add(await sender.SendAsync(Message(), CancellationToken.None));

        Assert.Equal(EmailSendStatus.Success, results[0].Status);
        Assert.Equal(EmailSendStatus.Success, results[1].Status);
        Assert.Equal(EmailSendStatus.TransientError, results[2].Status);
        Assert.Contains("Limite", results[2].Error);
        Assert.Equal(2, _inner.Calls);

        // Rejeição local não é falha do provedor: o circuito continua fechado.
        Assert.Null(sender.RetryAfter);
    }

    private sealed class ScriptedSender : IEmailSender
    {
        public EmailSendResult Next { get; set; } = EmailSendResult.Success("prov");
        public int Calls { get; private set; }

        public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Next);
        }
    }
}
