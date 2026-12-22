using RabbitMQ.Client;

namespace EmailService.Infrastructure.Messaging;

/// <summary>Mensagens prontas (ainda não entregues) em cada fila.</summary>
public sealed record QueueDepths(uint SendQueue, uint DeadLetterQueue);

/// <summary>
/// Lê a profundidade das filas com <c>queue.declare passive</c>: só consulta
/// (não cria nem altera), e falha se a fila não existir.
/// <para>
/// O AMQP informa só as mensagens prontas; as já entregues e ainda sem ACK
/// (em processamento) não entram na conta. A idade da mensagem mais antiga
/// não é exposta pelo protocolo; ela é medida do lado do consumidor, pela
/// métrica de espera na fila.
/// </para>
/// </summary>
public sealed class RabbitMqQueueInspector(RabbitMqConnectionProvider connections)
{
    public async Task<QueueDepths> GetDepthsAsync(CancellationToken cancellationToken)
    {
        var connection = await connections.GetConnectionAsync(cancellationToken);
        // Canal curto: uma consulta passiva em fila inexistente fecha o canal com erro.
        await using var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken);

        var send = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.SendQueue, cancellationToken);
        var dlq = await channel.QueueDeclarePassiveAsync(RabbitMqTopology.DeadLetterQueue, cancellationToken);
        return new QueueDepths(send.MessageCount, dlq.MessageCount);
    }
}
