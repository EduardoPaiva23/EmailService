using EmailService.Application.Abstractions.Persistence;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.GetEmailStatus;
using EmailService.Application.UseCases.SendEmail;
using Microsoft.Extensions.Logging;

namespace EmailService.Application.UseCases.ManageEmail;

// Ações do operador sobre um e-mail existente. Nos dois casos:
//   - e-mail de outro cliente responde como inexistente (null -> 404);
//   - transição inválida lança InvalidEmailStatusTransitionException (-> 409);
//   - se o Worker alterar o e-mail entre a leitura e a gravação, o RowVersion
//     detecta e a gravação lança ConcurrencyConflictException (-> 409).

public sealed record EmailCommand(Guid ClientId, Guid EmailId);

/// <summary>Pending -> Cancelled.</summary>
public sealed class CancelEmailHandler(
    IEmailRepository emails,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    ILogger<CancelEmailHandler> logger)
{
    public async Task<EmailStatusResult?> HandleAsync(EmailCommand command, CancellationToken cancellationToken = default)
    {
        var email = await emails.GetByIdAsync(command.EmailId, cancellationToken);
        if (email is null || email.ClientId != command.ClientId)
            return null;

        email.Cancel(timeProvider.GetUtcNow().UtcDateTime);

        // O evento de envio pode continuar na Outbox ou na fila: quando o
        // consumidor o receber, verá Cancelled e vai ignorá-lo (Skipped).
        await unitOfWork.SaveChangesAsync(cancellationToken);

        logger.LogInformation("E-mail {EmailId} cancelado pelo cliente", email.Id);
        return EmailStatusResult.From(email);
    }
}

/// <summary>
/// Failed -> Pending, com <see cref="SendEmailOptions.MaxAttempts"/> tentativas
/// novas e um evento na Outbox, na mesma transação (o mesmo padrão do envio).
/// </summary>
public sealed class RetryEmailHandler(
    IEmailRepository emails,
    IOutboxRepository outbox,
    IUnitOfWork unitOfWork,
    TimeProvider timeProvider,
    SendEmailOptions options,
    ILogger<RetryEmailHandler> logger)
{
    public async Task<EmailStatusResult?> HandleAsync(EmailCommand command, CancellationToken cancellationToken = default)
    {
        var email = await emails.GetByIdAsync(command.EmailId, cancellationToken);
        if (email is null || email.ClientId != command.ClientId)
            return null;

        var now = timeProvider.GetUtcNow().UtcDateTime;
        email.RetryManually(now, options.MaxAttempts);
        outbox.Add(SendEmailMessage.ToOutbox(email, now, availableAt: now));

        await unitOfWork.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Retry manual do e-mail {EmailId}: {MaxAttempts} tentativas no total", email.Id, email.MaxAttempts);
        return EmailStatusResult.From(email);
    }
}
