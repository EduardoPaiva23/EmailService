using System.Text.Json;
using EmailService.Application.Abstractions.Messaging;
using EmailService.Application.Abstractions.Persistence;
using EmailService.Application.Messaging;
using EmailService.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace EmailService.Application.UseCases.ReprocessDeadLetters;

public enum DeadLetterAction
{
    /// <summary>E-mail ainda Pending: volta para a fila principal.</summary>
    Requeue,

    /// <summary>E-mail já em outro estado: a mensagem não tem mais o que fazer.</summary>
    Discard,

    /// <summary>Mensagem ilegível ou e-mail inexistente: fica para análise manual.</summary>
    Keep
}

public sealed record DeadLetterReprocessResult(int Requeued, int Discarded, int Kept)
{
    public int Total => Requeued + Discarded + Kept;
}

/// <summary>
/// Reprocessamento controlado da DLQ. Cada mensagem é avaliada contra o banco
/// (a fonte da verdade) antes de voltar à fila:
/// <list type="bullet">
///   <item>JSON inválido ou tipo desconhecido: <see cref="DeadLetterAction.Keep"/>;</item>
///   <item>e-mail não existe: <see cref="DeadLetterAction.Keep"/>;</item>
///   <item>e-mail Pending: <see cref="DeadLetterAction.Requeue"/>;</item>
///   <item>qualquer outro status: <see cref="DeadLetterAction.Discard"/>.</item>
/// </list>
/// Lê no máximo as mensagens que existiam no início (e o limite pedido): as
/// mantidas vão para o fim da DLQ e não são lidas de novo na mesma execução.
/// </summary>
public sealed class ReprocessDeadLettersHandler(
    IDeadLetterQueue deadLetters,
    IEmailRepository emails,
    ILogger<ReprocessDeadLettersHandler> logger)
{
    public async Task<DeadLetterReprocessResult> HandleAsync(int maxMessages, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxMessages, 1);

        var toRead = (int)Math.Min(await deadLetters.CountAsync(cancellationToken), (uint)maxMessages);
        logger.LogInformation("DLQ: {Count} mensagem(ns) para avaliar", toRead);

        int requeued = 0, discarded = 0, kept = 0;
        for (var i = 0; i < toRead; i++)
        {
            var message = await deadLetters.ReceiveAsync(cancellationToken);
            if (message is null)
                break; // a DLQ esvaziou antes do esperado (outro operador, purge)

            var (action, detail) = await DecideAsync(message, cancellationToken);
            switch (action)
            {
                case DeadLetterAction.Requeue:
                    await deadLetters.RequeueAsync(message, cancellationToken);
                    requeued++;
                    break;
                case DeadLetterAction.Discard:
                    await deadLetters.DiscardAsync(message, cancellationToken);
                    discarded++;
                    break;
                default:
                    await deadLetters.KeepAsync(message, cancellationToken);
                    kept++;
                    break;
            }

            logger.LogInformation("DLQ: mensagem {MessageId} ({Reason}) -> {Action}: {Detail}",
                message.MessageId, message.Reason ?? "motivo desconhecido", action, detail);
        }

        return new DeadLetterReprocessResult(requeued, discarded, kept);
    }

    private async Task<(DeadLetterAction, string)> DecideAsync(DeadLetter message, CancellationToken cancellationToken)
    {
        if (message.Type is not null && message.Type != SendEmailMessage.Type)
            return (DeadLetterAction.Keep, $"tipo desconhecido '{message.Type}'");

        var payload = TryDeserialize(message.Body);
        if (payload is null || payload.EmailId == Guid.Empty)
            return (DeadLetterAction.Keep, "conteúdo inválido");

        var email = await emails.GetByIdAsync(payload.EmailId, cancellationToken);
        if (email is null)
            return (DeadLetterAction.Keep, $"e-mail {payload.EmailId} não encontrado");

        return email.Status == EmailStatus.Pending
            ? (DeadLetterAction.Requeue, $"e-mail {email.Id} ainda Pending")
            : (DeadLetterAction.Discard, $"e-mail {email.Id} já está {email.Status}");
    }

    private static SendEmailMessage? TryDeserialize(string body)
    {
        try
        {
            return JsonSerializer.Deserialize<SendEmailMessage>(body, SendEmailMessage.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
