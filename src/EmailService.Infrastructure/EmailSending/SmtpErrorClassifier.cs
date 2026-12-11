using EmailService.Application.Abstractions.EmailSending;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;

namespace EmailService.Infrastructure.EmailSending;

/// <summary>
/// Classificação de erros SMTP (seção 3 do roadmap).
/// <list type="bullet">
/// <item>Servidor respondeu 4xx: temporário. 5xx: permanente.</item>
/// <item>Falha de autenticação ou TLS: temporário. É problema de configuração,
/// não do e-mail; marcar a mensagem como permanente perderia e-mails válidos.</item>
/// <item>Falha de conexão antes do fim do conteúdo: temporário (o servidor descartou a transação).</item>
/// <item>Falha de conexão depois do fim do conteúdo: ambíguo (o servidor pode ter aceitado).</item>
/// </list>
/// </summary>
public static class SmtpErrorClassifier
{
    public static EmailSendResult Classify(Exception exception, bool contentFullySent) => exception switch
    {
        SmtpCommandException command => FromServerReply(command, contentFullySent),

        AuthenticationException or SslHandshakeException or ServiceNotAuthenticatedException =>
            new EmailSendResult(EmailSendStatus.TransientError, Error: Describe(exception)),

        // Rede, timeout, protocolo, desconexão: o que importa é até onde a transação chegou.
        _ => new EmailSendResult(
            contentFullySent ? EmailSendStatus.Ambiguous : EmailSendStatus.TransientError,
            Error: Describe(exception))
    };

    private static EmailSendResult FromServerReply(SmtpCommandException command, bool contentFullySent)
    {
        var code = (int)command.StatusCode;
        var error = $"{code} {command.Message}";

        if (IsAuthenticationFailure(command))
            return new EmailSendResult(EmailSendStatus.TransientError, SmtpStatusCode: code, Error: error);

        return code switch
        {
            >= 500 and < 600 => new EmailSendResult(EmailSendStatus.PermanentError, SmtpStatusCode: code, Error: error),
            >= 400 and < 500 => new EmailSendResult(EmailSendStatus.TransientError, SmtpStatusCode: code, Error: error),
            // Código fora do esperado (ex.: 3xx no lugar errado): trata como falha de protocolo.
            _ => new EmailSendResult(
                contentFullySent ? EmailSendStatus.Ambiguous : EmailSendStatus.TransientError,
                SmtpStatusCode: code, Error: error)
        };
    }

    private static bool IsAuthenticationFailure(SmtpCommandException command) =>
        command.Command == SmtpCommand.Auth
        || command.StatusCode is SmtpStatusCode.AuthenticationRequired
            or SmtpStatusCode.AuthenticationMechanismTooWeak
            or SmtpStatusCode.AuthenticationInvalidCredentials
            or SmtpStatusCode.EncryptionRequiredForAuthenticationMechanism;

    private static string Describe(Exception exception) => $"{exception.GetType().Name}: {exception.Message}";
}
