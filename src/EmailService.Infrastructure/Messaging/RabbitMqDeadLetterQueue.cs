using System.Text;
using EmailService.Application.Abstractions.Messaging;
using RabbitMQ.Client;

namespace EmailService.Infrastructure.Messaging;

/// <summary>
/// Lê a <c>email.dlq</c> com <c>BasicGet</c> (pull, uma mensagem por vez) em
/// vez de um consumidor (push): o operador controla quantas mensagens são
/// avaliadas, e nada chega sem ser pedido.
/// <para>
/// As mensagens são lidas sem auto-ack. Enquanto não há uma ação, elas
/// continuam "em voo"; se o canal fechar, o broker as devolve à DLQ.
/// Republicar usa Publisher Confirms e só depois confirma (ack) a original.
/// </para>
/// </summary>
public sealed class RabbitMqDeadLetterQueue(RabbitMqConnectionProvider connections, RabbitMqOptions options)
    : IDeadLetterQueue
{
    /// <summary>Guarda o motivo original ao mover a mensagem para o fim da DLQ.</summary>
    public const string OriginalReasonHeader = "x-emailservice-dead-reason";

    private IChannel? _channel;

    public async Task<uint> CountAsync(CancellationToken cancellationToken)
    {
        var channel = await GetChannelAsync(cancellationToken);
        var queue = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.DeadLetterQueue, cancellationToken);
        return queue.MessageCount;
    }

    public async Task<DeadLetter?> ReceiveAsync(CancellationToken cancellationToken)
    {
        var channel = await GetChannelAsync(cancellationToken);
        var result = await channel.BasicGetAsync(RabbitMqTopology.DeadLetterQueue, autoAck: false, cancellationToken);
        if (result is null)
            return null;

        var properties = result.BasicProperties;
        var message = new DeadLetter(
            result.DeliveryTag,
            properties.MessageId,
            properties.Type,
            Encoding.UTF8.GetString(result.Body.Span),
            MessageHeaders.ReadString(properties.Headers, "x-first-death-reason") ?? MessageHeaders.ReadString(properties.Headers, OriginalReasonHeader));

        // O corpo e as propriedades ficam guardados para republicar sem perda.
        _received[result.DeliveryTag] = (properties, result.Body.ToArray());
        return message;
    }

    public async Task RequeueAsync(DeadLetter message, CancellationToken cancellationToken)
    {
        var (original, body) = Take(message);

        // Mensagem nova para a fila principal: sem os cabeçalhos de morte, e
        // com a contagem de entregas (x-delivery-limit) começando do zero.
        var properties = new BasicProperties
        {
            Persistent = true,
            MessageId = original.MessageId,
            Type = original.Type,
            ContentType = original.ContentType,
            CorrelationId = original.CorrelationId,
            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            Headers = new Dictionary<string, object?>
            {
                [MessageHeaders.PublishedAtMs] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }
        };
        // O trace do e-mail continua depois do reprocessamento.
        if (MessageHeaders.ReadString(original.Headers, MessageHeaders.TraceParent) is { } traceParent)
            properties.Headers[MessageHeaders.TraceParent] = traceParent;

        var channel = await GetChannelAsync(cancellationToken);
        await channel.BasicPublishAsync(
            RabbitMqTopology.Exchange, RabbitMqTopology.SendRoutingKey, mandatory: true, properties, body, cancellationToken);
        await channel.BasicAckAsync(message.DeliveryTag, multiple: false, cancellationToken);
    }

    public async Task DiscardAsync(DeadLetter message, CancellationToken cancellationToken)
    {
        Take(message);
        var channel = await GetChannelAsync(cancellationToken);
        await channel.BasicAckAsync(message.DeliveryTag, multiple: false, cancellationToken);
    }

    public async Task KeepAsync(DeadLetter message, CancellationToken cancellationToken)
    {
        var (original, body) = Take(message);

        // Nack com requeue a devolveria ao início da fila, e o próximo BasicGet
        // leria a mesma mensagem. Publicar de novo a coloca no fim.
        var properties = new BasicProperties(original);
        properties.Headers = new Dictionary<string, object?>(original.Headers ?? new Dictionary<string, object?>());
        if (message.Reason is not null)
            properties.Headers[OriginalReasonHeader] = message.Reason;

        var channel = await GetChannelAsync(cancellationToken);
        // Exchange padrão (""): entrega direto na fila com o nome da routing key.
        await channel.BasicPublishAsync(
            "", RabbitMqTopology.DeadLetterQueue, mandatory: true, properties, body, cancellationToken);
        await channel.BasicAckAsync(message.DeliveryTag, multiple: false, cancellationToken);
    }

    private readonly Dictionary<ulong, (IReadOnlyBasicProperties Properties, byte[] Body)> _received = [];

    private (IReadOnlyBasicProperties Properties, byte[] Body) Take(DeadLetter message)
    {
        if (!_received.Remove(message.DeliveryTag, out var entry))
            throw new InvalidOperationException($"A mensagem {message.DeliveryTag} não está pendente nesta sessão.");
        return entry;
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is not null)
            return _channel;

        var connection = await connections.GetConnectionAsync(cancellationToken);
        var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            cancellationToken);
        await RabbitMqTopology.DeclareAsync(channel, options.DeliveryLimit, cancellationToken);

        _channel = channel;
        return channel;
    }

    public async ValueTask DisposeAsync()
    {
        // Mensagens recebidas e sem ação voltam para a DLQ quando o canal fecha.
        if (_channel is not null)
            await _channel.DisposeAsync();
    }
}
