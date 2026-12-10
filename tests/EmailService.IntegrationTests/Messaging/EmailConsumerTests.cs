using System.Collections.Concurrent;
using System.Text;
using EmailService.Application.Abstractions.EmailSending;
using EmailService.Application.Messaging;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;
using EmailService.Infrastructure.EmailSending;
using EmailService.Infrastructure.Messaging;
using EmailService.Infrastructure.Persistence;
using EmailService.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace EmailService.IntegrationTests.Messaging;

/// <summary>
/// Consumidor real contra RabbitMQ e SQL Server reais: a mensagem é publicada
/// direto na exchange (sem Outbox) e o teste espera o efeito no banco ou na DLQ.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class EmailConsumerTests(SqlServerFixture sql, RabbitMqFixture rabbit)
    : IClassFixture<RabbitMqFixture>, IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly CountingEmailSender _sender = new(
        new FakeEmailSender(new FakeEmailSenderOptions { Delay = TimeSpan.FromMilliseconds(50) },
            NullLogger<FakeEmailSender>.Instance));

    private ServiceProvider _provider = null!;
    private RabbitMqEmailConsumer _consumer = null!;

    public async Task InitializeAsync()
    {
        var settings = new Dictionary<string, string?>(rabbit.Settings)
        {
            ["ConnectionStrings:EmailServiceDb"] = sql.ConnectionString,
            ["RabbitMq:PrefetchCount"] = "10",
            ["RabbitMq:ConsumerConcurrency"] = "4"
        };
        _provider = SqlServerFixture.BuildProvider(settings,
            services => services.Replace(ServiceDescriptor.Singleton<IEmailSender>(_sender)));

        await using (var connection = await rabbit.ConnectAsync())
        await using (var channel = await connection.CreateChannelAsync())
        {
            await RabbitMqTopology.DeclareAsync(channel, deliveryLimit: 5, CancellationToken.None);
            await channel.QueuePurgeAsync(RabbitMqTopology.SendQueue);
            await channel.QueuePurgeAsync(RabbitMqTopology.DeadLetterQueue);
        }

        _consumer = _provider.GetRequiredService<RabbitMqEmailConsumer>();
        await _consumer.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _consumer.StopAsync(CancellationToken.None);
        await _provider.DisposeAsync();
    }

    [Fact]
    public async Task PendingEmail_IsSent_WithOneSuccessfulAttempt()
    {
        var email = await CreateEmailAsync("cliente@example.com");

        await PublishAsync(Message(email));

        var stored = await WaitForStatusAsync(email.Id, EmailStatus.Sent);
        Assert.StartsWith("fake-", stored.ProviderMessageId);
        Assert.Null(stored.LockedUntil);
        var attempt = Assert.Single(await AttemptsAsync(email.Id));
        Assert.Equal(AttemptOutcome.Success, attempt.Outcome);
        Assert.NotNull(attempt.FinishedAt);
        Assert.Equal(1, _sender.CountFor(email.Id));
    }

    [Fact]
    public async Task DuplicateMessages_SendTheEmailOnlyOnce()
    {
        var email = await CreateEmailAsync("cliente@example.com");
        var message = Message(email);

        // Cinco cópias com concorrência 4: algumas chegam juntas e disputam a
        // transição Pending -> Processing; o RowVersion deixa só uma vencer.
        for (var i = 0; i < 5; i++)
            await PublishAsync(message);

        await WaitForStatusAsync(email.Id, EmailStatus.Sent);
        await WaitUntilAsync(async () => await MessageCountAsync(RabbitMqTopology.SendQueue) == 0
                                         && _sender.InFlight == 0);

        Assert.Equal(1, _sender.CountFor(email.Id));
        Assert.Single(await AttemptsAsync(email.Id));
        Assert.Equal(0u, await MessageCountAsync(RabbitMqTopology.DeadLetterQueue));
    }

    [Fact]
    public async Task FailedSend_IsRecordedAsFailed_AndMessageIsAcked()
    {
        var email = await CreateEmailAsync("fail-permanent@example.com");

        await PublishAsync(Message(email));

        var stored = await WaitForStatusAsync(email.Id, EmailStatus.Failed);
        Assert.Contains("550", stored.LastError);
        var attempt = Assert.Single(await AttemptsAsync(email.Id));
        Assert.Equal(AttemptOutcome.PermanentError, attempt.Outcome);
        Assert.Equal(550, attempt.SmtpStatusCode);

        // A falha fica no banco, não na fila: nada de DLQ.
        await WaitUntilAsync(async () => await MessageCountAsync(RabbitMqTopology.SendQueue) == 0);
        Assert.Equal(0u, await MessageCountAsync(RabbitMqTopology.DeadLetterQueue));
    }

    [Fact]
    public async Task InvalidMessage_GoesToDeadLetterQueue()
    {
        var messageId = Guid.NewGuid().ToString();

        await PublishAsync("isto não é JSON"u8.ToArray(), messageId);

        var dead = await WaitForDeadLetterAsync(messageId);
        Assert.Equal("isto não é JSON", Encoding.UTF8.GetString(dead.Body.Span));
        Assert.Equal(0, _sender.Total);
    }

    [Fact]
    public async Task MessageForUnknownEmail_GoesToDeadLetterQueue()
    {
        var message = new SendEmailMessage(Guid.NewGuid(), Guid.NewGuid(), DateTime.UtcNow);
        var messageId = Guid.NewGuid().ToString();

        await PublishAsync(Encoding.UTF8.GetBytes(message.ToJson()), messageId);

        await WaitForDeadLetterAsync(messageId);
        Assert.Equal(0, _sender.Total);
    }

    // ---------- apoio ----------

    private static SendEmailMessage Message(Email email) => new(email.Id, email.CorrelationId, email.CreatedAt);

    private async Task<Email> CreateEmailAsync(string recipient)
    {
        var client = await sql.CreateClientAsync();
        var email = Email.Create(client.Id, Guid.NewGuid(), recipient, "Assunto", "<p>Olá</p>", true, 5,
            DateTime.UtcNow);

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Emails.Add(email);
        await db.SaveChangesAsync();
        return email;
    }

    private Task PublishAsync(SendEmailMessage message) =>
        PublishAsync(Encoding.UTF8.GetBytes(message.ToJson()), Guid.NewGuid().ToString(), message.CorrelationId);

    private async Task PublishAsync(byte[] body, string messageId, Guid? correlationId = null)
    {
        await using var connection = await rabbit.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync(new CreateChannelOptions(true, true));
        var properties = new BasicProperties
        {
            MessageId = messageId,
            CorrelationId = correlationId?.ToString(),
            ContentType = "application/json",
            DeliveryMode = DeliveryModes.Persistent
        };
        await channel.BasicPublishAsync(RabbitMqTopology.Exchange, RabbitMqTopology.SendRoutingKey,
            mandatory: true, properties, body);
    }

    private async Task<Email> WaitForStatusAsync(Guid emailId, EmailStatus status)
    {
        Email? stored = null;
        await WaitUntilAsync(async () =>
        {
            await using var scope = _provider.CreateAsyncScope();
            stored = await scope.ServiceProvider.GetRequiredService<AppDbContext>()
                .Emails.AsNoTracking().SingleAsync(e => e.Id == emailId);
            return stored.Status == status;
        }, () => $"esperado {status}, último status {stored?.Status}");
        return stored!;
    }

    private async Task<List<EmailAttempt>> AttemptsAsync(Guid emailId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .EmailAttempts.AsNoTracking().Where(a => a.EmailId == emailId).ToListAsync();
    }

    private async Task<uint> MessageCountAsync(string queue)
    {
        await using var connection = await rabbit.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        return await channel.MessageCountAsync(queue);
    }

    private async Task<BasicGetResult> WaitForDeadLetterAsync(string messageId)
    {
        await using var connection = await rabbit.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        BasicGetResult? found = null;
        await WaitUntilAsync(async () =>
        {
            while (await channel.BasicGetAsync(RabbitMqTopology.DeadLetterQueue, autoAck: true) is { } result)
            {
                if (result.BasicProperties.MessageId == messageId)
                {
                    found = result;
                    return true;
                }
            }
            return false;
        }, () => $"mensagem {messageId} não chegou à DLQ");
        return found!;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, Func<string>? describe = null)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Tempo esgotado: " + (describe?.Invoke() ?? "condição não atendida"));
            await Task.Delay(100);
        }
    }

    /// <summary>Decorador que conta os envios por e-mail (para provar que não há envio duplicado).</summary>
    private sealed class CountingEmailSender(IEmailSender inner) : IEmailSender
    {
        private readonly ConcurrentDictionary<Guid, int> _counts = new();
        private int _inFlight;

        public int InFlight => Volatile.Read(ref _inFlight);
        public int Total => _counts.Values.Sum();
        public int CountFor(Guid emailId) => _counts.GetValueOrDefault(emailId);

        public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
        {
            _counts.AddOrUpdate(message.EmailId, 1, (_, n) => n + 1);
            Interlocked.Increment(ref _inFlight);
            try
            {
                return await inner.SendAsync(message, cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }
}
