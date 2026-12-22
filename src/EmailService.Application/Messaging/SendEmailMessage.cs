using System.Text.Json;
using EmailService.Application.Diagnostics;
using EmailService.Domain.Entities;

namespace EmailService.Application.Messaging;

/// <summary>
/// Evento publicado no RabbitMQ (via Outbox). É pequeno de propósito: o
/// Worker busca o conteúdo do e-mail no banco.
/// </summary>
public sealed record SendEmailMessage(Guid EmailId, Guid CorrelationId, DateTime CreatedAt)
{
    /// <summary>Valor de OutboxMessage.Type para este evento.</summary>
    public const string Type = "SendEmail";

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>
    /// Evento de envio para a Outbox. O Dispatcher só o publica a partir de
    /// <paramref name="availableAt"/>: é assim que retry e adiamento são
    /// agendados (decisão D2: sem filas com atraso no RabbitMQ).
    /// </summary>
    public static OutboxMessage ToOutbox(Email email, DateTime now, DateTime availableAt) =>
        OutboxMessage.Create(
            Type,
            new SendEmailMessage(email.Id, email.CorrelationId, now).ToJson(),
            occurredAt: now,
            availableAt: availableAt,
            // Quem grava o evento (API, Worker) está dentro de um trace; o
            // contexto vai junto para o trace continuar na publicação e no envio.
            traceParent: EmailServiceDiagnostics.CurrentTraceParent());
}
