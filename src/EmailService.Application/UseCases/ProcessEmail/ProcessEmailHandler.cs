using EmailService.Application.Abstractions.EmailSending;
using EmailService.Application.Abstractions.Persistence;
using EmailService.Application.Exceptions;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace EmailService.Application.UseCases.ProcessEmail;

public sealed class EmailProcessingOptions
{
    public const string SectionName = "EmailProcessing";

    /// <summary>
    /// Validade do lease de Processing (LockedUntil). Deve cobrir com folga o
    /// tempo máximo de um envio; vencido, o job de recuperação (Etapa 7)
    /// devolve o e-mail para Pending.
    /// </summary>
    public TimeSpan LockDuration { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Identifica esta instância em EmailAttempts.WorkerId.</summary>
    public string WorkerId { get; init; } =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}";
}

/// <summary>O que o consumidor deve fazer com a mensagem depois do processamento.</summary>
public enum ProcessEmailOutcome
{
    /// <summary>Enviado e gravado como Sent. ACK.</summary>
    Sent,

    /// <summary>Envio falhou e foi gravado como Failed. ACK (a falha está no banco, não na fila).</summary>
    Failed,

    /// <summary>Não estava Pending (duplicata, cancelado, outra instância assumiu). ACK sem enviar.</summary>
    Skipped,

    /// <summary>O e-mail não existe: a mensagem não pode ser processada. Reject → DLQ.</summary>
    NotFound
}

/// <summary>
/// Processa uma mensagem da fila email.send (passos 7 a 11 da seção 3).
/// Nesta etapa ainda não há retry: qualquer falha marca Failed.
/// </summary>
public sealed class ProcessEmailHandler(
    IEmailRepository emails,
    IUnitOfWork unitOfWork,
    IEmailSender sender,
    TimeProvider timeProvider,
    EmailProcessingOptions options,
    ILogger<ProcessEmailHandler> logger)
{
    public async Task<ProcessEmailOutcome> HandleAsync(Guid emailId, CancellationToken cancellationToken = default)
    {
        var email = await emails.GetByIdAsync(emailId, cancellationToken);
        if (email is null)
        {
            logger.LogWarning("E-mail {EmailId} não encontrado.", emailId);
            return ProcessEmailOutcome.NotFound;
        }

        // Idempotência, 1ª camada: só e-mails Pending são processados.
        if (email.Status != EmailStatus.Pending)
        {
            logger.LogInformation("E-mail {EmailId} está {Status}; mensagem descartada.", emailId, email.Status);
            return ProcessEmailOutcome.Skipped;
        }

        // 1ª gravação: Pending -> Processing, com lease, e a tentativa aberta.
        var now = timeProvider.GetUtcNow().UtcDateTime;
        email.StartProcessing(now, now + options.LockDuration);
        var attempt = EmailAttempt.Start(email.Id, email.Attempts + 1, now, options.WorkerId);
        emails.AddAttempt(attempt);
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (ConcurrencyConflictException)
        {
            // Idempotência, 2ª camada: o RowVersion mudou, outra instância assumiu o e-mail.
            logger.LogInformation("E-mail {EmailId} assumido por outra instância; mensagem descartada.", emailId);
            return ProcessEmailOutcome.Skipped;
        }

        var result = await SendAsync(email, cancellationToken);

        // 2ª gravação: resultado da tentativa e novo status.
        var finishedAt = timeProvider.GetUtcNow().UtcDateTime;
        attempt.Finish(finishedAt, ToAttemptOutcome(result.Status), result.SmtpStatusCode, result.Error);
        if (result.Status == EmailSendStatus.Success)
            email.MarkSent(finishedAt, result.ProviderMessageId);
        else
            email.MarkFailed(finishedAt, result.Error ?? result.Status.ToString());
        await unitOfWork.SaveChangesAsync(cancellationToken);

        logger.LogInformation("E-mail {EmailId}: {Status} (tentativa {Attempt}, {DurationMs} ms).",
            email.Id, email.Status, attempt.AttemptNumber, attempt.DurationMs);
        return email.Status == EmailStatus.Sent ? ProcessEmailOutcome.Sent : ProcessEmailOutcome.Failed;
    }

    private async Task<EmailSendResult> SendAsync(Email email, CancellationToken cancellationToken)
    {
        try
        {
            return await sender.SendAsync(
                new EmailMessage(email.Id, email.Recipient, email.Subject, email.Body, email.IsHtml), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Erro inesperado: não se sabe se o provedor aceitou, então o resultado é ambíguo.
            logger.LogError(ex, "Erro inesperado ao enviar o e-mail {EmailId}.", email.Id);
            return new EmailSendResult(EmailSendStatus.Ambiguous, Error: ex.Message);
        }
    }

    private static AttemptOutcome ToAttemptOutcome(EmailSendStatus status) => status switch
    {
        EmailSendStatus.Success => AttemptOutcome.Success,
        EmailSendStatus.TransientError => AttemptOutcome.TransientError,
        EmailSendStatus.PermanentError => AttemptOutcome.PermanentError,
        _ => AttemptOutcome.Unknown
    };
}
