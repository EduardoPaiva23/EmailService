using EmailService.Application.Messaging;
using RabbitMQ.Client;

namespace EmailService.Infrastructure.Messaging;

/// <summary>
/// Topologia do RabbitMQ (seção 6 do roadmap):
/// <code>
/// email.exchange (direct) --[email.send]--> email.send (quorum; DLX = email.dlx; delivery-limit)
/// email.dlx (fanout) -----------------------> email.dlq (quorum)
/// </code>
/// A declaração é idempotente: declarar de novo com os mesmos argumentos não
/// altera nada, então API e Worker podem declará-la ao iniciar.
/// </summary>
public static class RabbitMqTopology
{
    public const string Exchange = "email.exchange";
    public const string SendQueue = "email.send";
    public const string SendRoutingKey = "email.send";
    public const string DeadLetterExchange = "email.dlx";
    public const string DeadLetterQueue = "email.dlq";

    public static async Task DeclareAsync(IChannel channel, int deliveryLimit, CancellationToken cancellationToken)
    {
        // Exchanges duráveis: sobrevivem a um restart do broker.
        await channel.ExchangeDeclareAsync(Exchange, ExchangeType.Direct, durable: true, autoDelete: false,
            cancellationToken: cancellationToken);

        // Fanout ignora a routing key: toda mensagem "morta" vai para a DLQ,
        // mesmo chegando com a routing key original (email.send).
        await channel.ExchangeDeclareAsync(DeadLetterExchange, ExchangeType.Fanout, durable: true, autoDelete: false,
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(DeadLetterQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" },
            cancellationToken: cancellationToken);
        await channel.QueueBindAsync(DeadLetterQueue, DeadLetterExchange, routingKey: "",
            cancellationToken: cancellationToken);

        await channel.QueueDeclareAsync(SendQueue, durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                // Quorum queue: replicada via Raft, indicada para dados que não podem se perder.
                ["x-queue-type"] = "quorum",
                // Mensagens rejeitadas sem requeue, ou além do limite de entregas, vão para cá.
                ["x-dead-letter-exchange"] = DeadLetterExchange,
                // Explícito: o RabbitMQ 4 tem um padrão, mas não queremos depender dele.
                ["x-delivery-limit"] = deliveryLimit
            },
            cancellationToken: cancellationToken);
        await channel.QueueBindAsync(SendQueue, Exchange, SendRoutingKey, cancellationToken: cancellationToken);
    }

    /// <summary>Routing key de cada tipo de evento da Outbox.</summary>
    public static string RoutingKeyFor(string messageType) => messageType switch
    {
        SendEmailMessage.Type => SendRoutingKey,
        _ => throw new NotSupportedException($"Não há rota para eventos do tipo '{messageType}'.")
    };
}
