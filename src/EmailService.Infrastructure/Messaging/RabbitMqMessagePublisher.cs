using System.Text;
using EmailService.Application.Abstractions.Messaging;
using RabbitMQ.Client;

namespace EmailService.Infrastructure.Messaging;

/// <summary>
/// Publica com Publisher Confirms: <see cref="PublishAsync"/> só termina depois
/// do ack do broker e lança <see cref="RabbitMQ.Client.Exceptions.PublishException"/>
/// em caso de nack ou de mensagem sem rota (mandatory).
/// </summary>
public sealed class RabbitMqMessagePublisher(RabbitMqConnectionProvider connections, RabbitMqOptions options)
    : IMessagePublisher, IAsyncDisposable
{
    // Um canal compartilhado; as publicações são serializadas por este lock.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IChannel? _channel;

    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        var routingKey = RabbitMqTopology.RoutingKeyFor(message.Type);

        var properties = new BasicProperties
        {
            // Persistente: o broker grava em disco e a mensagem sobrevive a um restart.
            Persistent = true,
            // O id do OutboxMessage permite ao consumidor detectar entregas repetidas.
            MessageId = message.MessageId.ToString(),
            Type = message.Type,
            ContentType = "application/json",
            CorrelationId = message.CorrelationId?.ToString(),
            Timestamp = new AmqpTimestamp(DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
            Headers = new Dictionary<string, object?>
            {
                [MessageHeaders.PublishedAtMs] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            }
        };
        if (message.TraceParent is not null)
            properties.Headers[MessageHeaders.TraceParent] = message.TraceParent;

        await _lock.WaitAsync(cancellationToken);
        try
        {
            var channel = await GetChannelAsync(cancellationToken);
            try
            {
                // mandatory: sem fila para a routing key, o broker devolve a mensagem
                // (em vez de descartá-la e confirmar), e isso vira PublishReturnException.
                await channel.BasicPublishAsync(
                    RabbitMqTopology.Exchange, routingKey, mandatory: true, properties,
                    Encoding.UTF8.GetBytes(message.Payload), cancellationToken);
            }
            catch when (!channel.IsOpen)
            {
                // Canal fechado (broker caiu, erro de protocolo): será recriado na próxima publicação.
                await DiscardChannelAsync();
                throw;
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<IChannel> GetChannelAsync(CancellationToken cancellationToken)
    {
        if (_channel is { IsOpen: true })
            return _channel;

        await DiscardChannelAsync();

        var connection = await connections.GetConnectionAsync(cancellationToken);
        var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true),
            cancellationToken);

        // Garante que exchange, filas e bindings existem antes da primeira publicação.
        await RabbitMqTopology.DeclareAsync(channel, options.DeliveryLimit, cancellationToken);

        _channel = channel;
        return channel;
    }

    private async Task DiscardChannelAsync()
    {
        if (_channel is null) return;
        try { await _channel.DisposeAsync(); } catch { /* canal já quebrado */ }
        _channel = null;
    }

    public async ValueTask DisposeAsync()
    {
        await DiscardChannelAsync();
        _lock.Dispose();
    }
}
