using System.Diagnostics;
using EmailService.Application.Abstractions.EmailSending;
using EmailService.Application.Abstractions.Persistence;
using EmailService.Application.Diagnostics;
using EmailService.Application.Exceptions;
using EmailService.Application.Messaging;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace EmailService.Application.UseCases.ProcessEmail;

public sealed class EmailProcessingOptions
{
    public const string SectionName = "EmailProcessing";

    /// <summary>
    /// Validade do lease de Processing (LockedUntil). Deve cobrir com folga o
    /// tempo máximo de um envio; vencido, o job de recuperação devolve o
    /// e-mail para Pending.
    /// </summary>
    public TimeSpan LockDuration { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Identifica esta instância em EmailAttempts.WorkerId.</summary>
    public string WorkerId { get; init; } =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}";
}

/// <summary>Resultado do processamento. Todos, exceto NotFound, terminam em ACK.</summary>
public enum ProcessEmailOutcome
{
    /// <summary>Enviado e gravado como Sent.</summary>
    Sent,

    /// <summary>Falhou com tentativas restantes: voltou para Pending com novo evento agendado na Outbox.</summary>
    RetryScheduled,

    /// <summary>Provedor indisponível (circuito aberto): adiado sem enviar e sem consumir tentativa.</summary>
    Postponed,

    /// <summary>Erro permanente ou tentativas esgotadas: gravado como Failed.</summary>
    Failed,

    /// <summary>Não estava Pending ou outra instância venceu a disputa. Nada a fazer.</summary>
    Skipped,

    /// <summary>O e-mail não existe: a mensagem não pode ser processada. Reject → DLQ.</summary>
    NotFound
}

/// <summary>Processa uma mensagem da fila email.send (passos 7 a 11 da seção 3).</summary>
public sealed class ProcessEmailHandler(
    IEmailRepository emails,
    IOutboxRepository outbox,
    IUnitOfWork unitOfWork,
    IEmailSender sender,
    IEmailSenderAvailability availability,
    RetryBackoff backoff,
    TimeProvider timeProvider,
    EmailProcessingOptions options,
    EmailMetrics metrics,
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

        // Circuito aberto: nem começa. Adia sem tocar no contador de tentativas.
        if (availability.RetryAfter is { } wait)
            return await PostponeAsync(email, wait, cancellationToken);

        // 1ª gravação: Pending -> Processing, com lease, e a tentativa aberta.
        var now = timeProvider.GetUtcNow().UtcDateTime;
        email.StartProcessing(now, now + options.LockDuration);
        var attempt = EmailAttempt.Start(email.Id, email.Attempts + 1, now, options.WorkerId);
        emails.AddAttempt(attempt);
        if (!await TrySaveAsync("assumir", email.Id, cancellationToken))
            return ProcessEmailOutcome.Skipped; // idempotência, 2ª camada: outra instância venceu

        var result = await SendAsync(email, cancellationToken);

        // 2ª gravação: resultado da tentativa, novo status e, se houver retry, o novo evento.
        var finishedAt = timeProvider.GetUtcNow().UtcDateTime;
        attempt.Finish(finishedAt, ToAttemptOutcome(result.Status), result.SmtpStatusCode, result.Error);
        var outcome = ApplyResult(email, result, finishedAt);
        if (!await TrySaveAsync("gravar o resultado de", email.Id, cancellationToken))
        {
            // O lease venceu durante o envio e a recuperação já reagendou o e-mail.
            // Se o envio deu certo, haverá uma duplicata (at-least-once): LockDuration
            // precisa cobrir com folga o tempo máximo de envio.
            return ProcessEmailOutcome.Skipped;
        }

        // Métricas só depois da gravação: o que foi medido é o que ficou no banco.
        metrics.SendAttempted(result.Status, finishedAt - now);
        if (outcome is ProcessEmailOutcome.Sent or ProcessEmailOutcome.Failed)
            metrics.EmailCompleted(email.Status, email.Attempts);
        else if (outcome == ProcessEmailOutcome.RetryScheduled)
            metrics.RetryScheduled();

        logger.LogInformation("E-mail {EmailId}: {Outcome} (tentativa {Attempt}, {DurationMs} ms).",
            email.Id, outcome, attempt.AttemptNumber, attempt.DurationMs);
        return outcome;
    }

    private ProcessEmailOutcome ApplyResult(Email email, EmailSendResult result, DateTime now)
    {
        if (result.Status == EmailSendStatus.Success)
        {
            email.MarkSent(now, result.ProviderMessageId);
            return ProcessEmailOutcome.Sent;
        }

        var error = result.Error ?? result.Status.ToString();
        var retryable = result.Status == EmailSendStatus.TransientError
                        || (result.Status == EmailSendStatus.Ambiguous && backoff.RetriesAmbiguousResults);

        if (retryable && email.HasAttemptsRemaining)
        {
            // A tentativa atual ainda não foi contada em Attempts: ela é a de número Attempts + 1.
            var nextAttemptAt = now + backoff.DelayAfter(email.Attempts + 1);
            email.ScheduleRetry(now, nextAttemptAt, error);
            outbox.Add(SendEmailMessage.ToOutbox(email, now, nextAttemptAt));
            return ProcessEmailOutcome.RetryScheduled;
        }

        email.MarkFailed(now, error);
        return ProcessEmailOutcome.Failed;
    }

    private async Task<ProcessEmailOutcome> PostponeAsync(Email email, TimeSpan wait, CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var nextAttemptAt = now + backoff.Spread(wait);
        email.Postpone(now, nextAttemptAt, "Provedor indisponível (circuito aberto); envio adiado.");
        outbox.Add(SendEmailMessage.ToOutbox(email, now, nextAttemptAt));

        if (!await TrySaveAsync("adiar", email.Id, cancellationToken))
            return ProcessEmailOutcome.Skipped;

        metrics.Postponed();
        logger.LogInformation("E-mail {EmailId} adiado para {NextAttemptAt:O}: provedor indisponível.",
            email.Id, nextAttemptAt);
        return ProcessEmailOutcome.Postponed;
    }

    /// <summary>Grava; false se o RowVersion mudou (outra instância ou a recuperação mexeu no e-mail).</summary>
    private async Task<bool> TrySaveAsync(string step, Guid emailId, CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (ConcurrencyConflictException)
        {
            logger.LogInformation("Conflito de concorrência ao {Step} o e-mail {EmailId}; mensagem descartada.",
                step, emailId);
            return false;
        }
    }

    private async Task<EmailSendResult> SendAsync(Email email, CancellationToken cancellationToken)
    {
        // Span da chamada ao provedor (Client: sai do processo). No trace, mostra
        // quanto do processamento foi o SMTP e quanto foi o banco.
        using var activity = EmailServiceDiagnostics.ActivitySource.StartActivity("send email", ActivityKind.Client);
        activity?.SetTag(EmailServiceDiagnostics.Tags.EmailId, email.Id);
        activity?.SetTag("emailservice.attempt", email.Attempts + 1);

        EmailSendResult result;
        try
        {
            result = await sender.SendAsync(
                new EmailMessage(email.Id, email.Recipient, email.Subject, email.Body, email.IsHtml), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Erro inesperado: não se sabe se o provedor aceitou, então o resultado é ambíguo.
            logger.LogError(ex, "Erro inesperado ao enviar o e-mail {EmailId}.", email.Id);
            activity?.AddException(ex);
            result = new EmailSendResult(EmailSendStatus.Ambiguous, Error: ex.Message);
        }

        activity?.SetTag(EmailServiceDiagnostics.Tags.Outcome, result.Status.ToString());
        if (result.Status != EmailSendStatus.Success)
            activity?.SetStatus(ActivityStatusCode.Error, result.Error);
        return result;
    }

    private static AttemptOutcome ToAttemptOutcome(EmailSendStatus status) => status switch
    {
        EmailSendStatus.Success => AttemptOutcome.Success,
        EmailSendStatus.TransientError => AttemptOutcome.TransientError,
        EmailSendStatus.PermanentError => AttemptOutcome.PermanentError,
        _ => AttemptOutcome.Unknown
    };
}
