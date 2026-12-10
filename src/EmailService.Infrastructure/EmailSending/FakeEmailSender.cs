using EmailService.Application.Abstractions.EmailSending;
using Microsoft.Extensions.Logging;

namespace EmailService.Infrastructure.EmailSending;

/// <summary>Seção de configuração <c>FakeEmailSender</c>.</summary>
public sealed class FakeEmailSenderOptions
{
    public const string SectionName = "FakeEmailSender";

    /// <summary>Latência simulada de cada envio.</summary>
    public TimeSpan Delay { get; init; } = TimeSpan.FromMilliseconds(200);
}

/// <summary>
/// Provedor simulado (Etapa 5): não envia nada, só registra no log.
/// O resultado depende do início do destinatário, para provocar cada caso
/// nos testes e na demonstração:
/// <list type="bullet">
/// <item><c>fail-permanent...</c>: erro permanente (SMTP 550).</item>
/// <item><c>fail-transient...</c>: erro temporário (SMTP 451).</item>
/// <item><c>fail-ambiguous...</c>: resultado desconhecido (timeout após enviar).</item>
/// <item>qualquer outro: sucesso.</item>
/// </list>
/// </summary>
public sealed class FakeEmailSender(FakeEmailSenderOptions options, ILogger<FakeEmailSender> logger) : IEmailSender
{
    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        if (options.Delay > TimeSpan.Zero)
            await Task.Delay(options.Delay, cancellationToken);

        var result = Simulate(message.To);
        logger.LogInformation("[FAKE] E-mail {EmailId} para {To}: {Status}.", message.EmailId, message.To, result.Status);
        return result;
    }

    private static EmailSendResult Simulate(string to)
    {
        if (to.StartsWith("fail-permanent", StringComparison.OrdinalIgnoreCase))
            return new EmailSendResult(EmailSendStatus.PermanentError, SmtpStatusCode: 550,
                Error: "550 5.1.1 Mailbox does not exist (simulado)");

        if (to.StartsWith("fail-transient", StringComparison.OrdinalIgnoreCase))
            return new EmailSendResult(EmailSendStatus.TransientError, SmtpStatusCode: 451,
                Error: "451 4.3.0 Temporary server error (simulado)");

        if (to.StartsWith("fail-ambiguous", StringComparison.OrdinalIgnoreCase))
            return new EmailSendResult(EmailSendStatus.Ambiguous,
                Error: "Timeout após enviar DATA; não se sabe se o provedor aceitou (simulado)");

        return EmailSendResult.Success("fake-" + Guid.NewGuid().ToString("N"));
    }
}
