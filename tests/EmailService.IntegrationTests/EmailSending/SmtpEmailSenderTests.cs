using System.Net;
using System.Net.Sockets;
using EmailService.Application.Abstractions.EmailSending;
using EmailService.Infrastructure.EmailSending;
using MailKit.Security;
using Microsoft.Extensions.Logging.Abstractions;

namespace EmailService.IntegrationTests.EmailSending;

/// <summary>SmtpEmailSender contra um servidor SMTP real (Mailpit).</summary>
public sealed class SmtpEmailSenderTests(MailpitFixture mailpit) : IClassFixture<MailpitFixture>, IAsyncLifetime
{
    private SmtpConnectionPool _pool = null!;
    private SmtpEmailSender _sender = null!;

    public Task InitializeAsync()
    {
        (_pool, _sender) = Create(mailpit.Port);
        return mailpit.ResetChaosAsync();
    }

    public async Task DisposeAsync()
    {
        await _pool.DisposeAsync();
        await mailpit.ResetChaosAsync();
    }

    private (SmtpConnectionPool, SmtpEmailSender) Create(int port)
    {
        var options = new SmtpOptions
        {
            Host = mailpit.Host,
            Port = port,
            Security = SecureSocketOptions.None,
            FromAddress = "nao-responda@emailservice.local",
            FromName = "Email Service",
            Timeout = TimeSpan.FromSeconds(5)
        };
        var pool = new SmtpConnectionPool(options, TimeProvider.System, NullLogger<SmtpConnectionPool>.Instance);
        return (pool, new SmtpEmailSender(pool, options, NullLogger<SmtpEmailSender>.Instance));
    }

    private static EmailMessage Email(string body, bool isHtml, string to = "cliente@example.com") =>
        new(Guid.NewGuid(), to, "Teste " + Guid.NewGuid().ToString("N"), body, isHtml);

    [Fact]
    public async Task HtmlEmail_IsDelivered_WithHtmlAndTextParts()
    {
        var email = Email("<h1>Olá</h1><p>Pedido <b>123</b> confirmado.</p>", isHtml: true);

        var result = await _sender.SendAsync(email, CancellationToken.None);

        Assert.Equal(EmailSendStatus.Success, result.Status);
        Assert.Equal(250, result.SmtpStatusCode);
        Assert.False(string.IsNullOrWhiteSpace(result.ProviderMessageId));

        var received = await mailpit.FindBySubjectAsync(email.Subject);
        Assert.NotNull(received);
        var message = received.Value;
        Assert.Contains("<b>123</b>", message.GetProperty("HTML").GetString());
        Assert.Contains("Pedido 123 confirmado.", message.GetProperty("Text").GetString());
        Assert.Equal($"{email.EmailId:N}@emailservice.local", message.GetProperty("MessageID").GetString());
        Assert.Equal("nao-responda@emailservice.local", message.GetProperty("From").GetProperty("Address").GetString());
        Assert.Equal("cliente@example.com", message.GetProperty("To")[0].GetProperty("Address").GetString());
    }

    [Fact]
    public async Task PlainTextEmail_IsDelivered_WithoutHtml()
    {
        var email = Email("Linha 1\nLinha 2 com acentuação", isHtml: false);

        var result = await _sender.SendAsync(email, CancellationToken.None);

        Assert.Equal(EmailSendStatus.Success, result.Status);
        var message = (await mailpit.FindBySubjectAsync(email.Subject))!.Value;
        Assert.Contains("Linha 2 com acentuação", message.GetProperty("Text").GetString());
        Assert.True(string.IsNullOrEmpty(message.GetProperty("HTML").GetString()));
    }

    [Fact]
    public async Task SequentialSends_ReuseOneConnection()
    {
        for (var i = 0; i < 3; i++)
            Assert.Equal(EmailSendStatus.Success,
                (await _sender.SendAsync(Email("Corpo", isHtml: false), CancellationToken.None)).Status);

        Assert.Equal(1, _pool.ConnectionsOpened);
    }

    [Fact]
    public async Task RecipientRejectedWith550_IsPermanent_AndNextSendWorks()
    {
        await mailpit.SetChaosAsync("Recipient", 550);
        var rejected = Email("Corpo", isHtml: false);

        var result = await _sender.SendAsync(rejected, CancellationToken.None);

        Assert.Equal(EmailSendStatus.PermanentError, result.Status);
        Assert.Equal(550, result.SmtpStatusCode);
        Assert.Equal(0, await mailpit.CountBySubjectAsync(rejected.Subject));

        // A conexão com erro foi descartada; o próximo envio abre outra e funciona.
        await mailpit.ResetChaosAsync();
        var next = await _sender.SendAsync(Email("Corpo", isHtml: false), CancellationToken.None);
        Assert.Equal(EmailSendStatus.Success, next.Status);
        Assert.Equal(2, _pool.ConnectionsOpened);
    }

    [Fact]
    public async Task SenderRejectedWith451_IsTransient()
    {
        await mailpit.SetChaosAsync("Sender", 451);

        var result = await _sender.SendAsync(Email("Corpo", isHtml: false), CancellationToken.None);

        Assert.Equal(EmailSendStatus.TransientError, result.Status);
        Assert.Equal(451, result.SmtpStatusCode);
    }

    [Fact]
    public async Task UnreachableServer_IsTransient()
    {
        var (pool, sender) = Create(GetClosedPort());
        await using var _ = pool;

        var result = await sender.SendAsync(Email("Corpo", isHtml: false), CancellationToken.None);

        Assert.Equal(EmailSendStatus.TransientError, result.Status);
        Assert.Null(result.SmtpStatusCode);
    }

    [Fact]
    public async Task InvalidRecipient_IsPermanent_WithoutTouchingTheServer()
    {
        var result = await _sender.SendAsync(Email("Corpo", isHtml: false, to: "sem-arroba"), CancellationToken.None);

        Assert.Equal(EmailSendStatus.PermanentError, result.Status);
        Assert.Equal(0, _pool.ConnectionsOpened);
    }

    private static int GetClosedPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port; // fechada ao sair do using
    }
}
