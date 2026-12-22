using EmailService.Application.Abstractions.Persistence;
using EmailService.Application.Diagnostics;
using EmailService.Application.Exceptions;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.ProcessEmail;
using EmailService.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace EmailService.Application.UseCases.RecoverAbandonedEmails;

/// <summary>Seção de configuração <c>Recovery</c>.</summary>
public sealed class RecoveryOptions
{
    public const string SectionName = "Recovery";

    /// <summary>Intervalo entre varreduras.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Máximo de e-mails recuperados por varredura.</summary>
    public int BatchSize { get; init; } = 100;
}

/// <summary>
/// Recupera e-mails presos em Processing com o lease vencido (o Worker caiu
/// no meio do envio). Passo 13 da seção 3: a tentativa fica como Unknown e o
/// e-mail é reagendado pelo mesmo caminho do retry.
/// </summary>
public sealed class RecoverAbandonedEmailsHandler(
    IEmailRepository emails,
    IOutboxRepository outbox,
    IUnitOfWork unitOfWork,
    RetryBackoff backoff,
    TimeProvider timeProvider,
    EmailMetrics metrics,
    ILogger<RecoverAbandonedEmailsHandler> logger)
{
    private const string AbandonedError =
        "Processamento abandonado: o lease expirou sem resultado (o Worker pode ter caído durante o envio).";

    public Task<IReadOnlyList<Guid>> FindAbandonedAsync(int batchSize, CancellationToken cancellationToken = default) =>
        emails.GetAbandonedIdsAsync(timeProvider.GetUtcNow().UtcDateTime, batchSize, cancellationToken);

    /// <summary>
    /// Recupera um e-mail. Deve ser chamado em um escopo próprio por e-mail:
    /// um conflito deixa alterações pendentes no contexto. Retorna false se
    /// não havia nada a fazer ou se outra instância chegou antes.
    /// </summary>
    public async Task<bool> RecoverAsync(Guid emailId, CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var email = await emails.GetByIdAsync(emailId, cancellationToken);

        // Confere de novo: entre a busca e agora, o Worker original pode ter terminado.
        if (email is null || email.Status != EmailStatus.Processing || email.LockedUntil >= now)
            return false;

        var attempt = await emails.GetOpenAttemptAsync(emailId, cancellationToken);
        attempt?.Finish(now, AttemptOutcome.Unknown, errorMessage: AbandonedError);

        if (email.HasAttemptsRemaining)
        {
            var nextAttemptAt = now + backoff.DelayAfter(email.Attempts + 1);
            email.ScheduleRetry(now, nextAttemptAt, AbandonedError);
            outbox.Add(SendEmailMessage.ToOutbox(email, now, nextAttemptAt));
        }
        else
        {
            email.MarkFailed(now, AbandonedError);
        }

        try
        {
            await unitOfWork.SaveChangesAsync(cancellationToken);
        }
        catch (ConcurrencyConflictException)
        {
            // Outra instância da recuperação, ou o Worker original, gravou antes.
            logger.LogInformation("E-mail {EmailId} alterado durante a recuperação; ignorado.", emailId);
            return false;
        }

        metrics.SendAbandoned();
        if (email.Status == EmailStatus.Failed)
            metrics.EmailCompleted(email.Status, email.Attempts);
        else
            metrics.RetryScheduled();

        logger.LogWarning("E-mail {EmailId} recuperado de Processing abandonado: {Status} (tentativa {Attempt}).",
            emailId, email.Status, email.Attempts);
        return true;
    }
}
