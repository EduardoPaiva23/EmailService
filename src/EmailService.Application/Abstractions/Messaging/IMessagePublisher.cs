namespace EmailService.Application.Abstractions.Messaging;

/// <summary>Mensagem a publicar no broker.</summary>
/// <param name="MessageId">Id do OutboxMessage; vai como MessageId da mensagem AMQP.</param>
/// <param name="Type">Tipo do evento (ex.: SendEmail).</param>
/// <param name="Payload">JSON do evento.</param>
/// <param name="CorrelationId">Propagado nos headers, para rastrear a requisição de ponta a ponta.</param>
/// <param name="TraceParent">Contexto W3C a propagar no cabeçalho <c>traceparent</c> da mensagem.</param>
public sealed record OutgoingMessage(Guid MessageId, string Type, string Payload, Guid? CorrelationId, string? TraceParent = null);

public interface IMessagePublisher
{
    /// <summary>
    /// Publica a mensagem e só retorna depois que o broker confirmar (ack).
    /// Lança exceção se o broker recusar (nack), se a mensagem não puder ser
    /// roteada para nenhuma fila ou se o broker estiver inacessível.
    /// </summary>
    Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken);
}
