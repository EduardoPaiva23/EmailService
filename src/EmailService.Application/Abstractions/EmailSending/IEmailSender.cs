namespace EmailService.Application.Abstractions.EmailSending;

/// <summary>O que o provedor precisa para enviar um e-mail.</summary>
public sealed record EmailMessage(Guid EmailId, string To, string Subject, string Body, bool IsHtml);

/// <summary>Classificação do resultado do envio (seção 3 do roadmap).</summary>
public enum EmailSendStatus
{
    /// <summary>O provedor aceitou a mensagem.</summary>
    Success = 1,

    /// <summary>Falhou antes do envio do conteúdo (ex.: 4xx, timeout de conexão). Pode tentar de novo.</summary>
    TransientError = 2,

    /// <summary>Rejeitado de forma definitiva (ex.: 5xx, destinatário inexistente).</summary>
    PermanentError = 3,

    /// <summary>Conexão perdida depois do envio do conteúdo: não se sabe se o provedor aceitou.</summary>
    Ambiguous = 4
}

public sealed record EmailSendResult(
    EmailSendStatus Status,
    string? ProviderMessageId = null,
    int? SmtpStatusCode = null,
    string? Error = null)
{
    public static EmailSendResult Success(string? providerMessageId) => new(EmailSendStatus.Success, providerMessageId);
}

/// <summary>
/// Envia um e-mail pelo provedor. Erros esperados do provedor voltam
/// classificados em <see cref="EmailSendResult"/>, sem exceção; exceções
/// ficam para o inesperado.
/// </summary>
public interface IEmailSender
{
    Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken);
}
