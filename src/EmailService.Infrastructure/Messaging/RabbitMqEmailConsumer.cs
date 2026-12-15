using System.Text.Json;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.ProcessEmail;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace EmailService.Infrastructure.Messaging;

/// <summary>
/// Consome a fila email.send com ACK manual e entrega cada mensagem ao
/// <see cref="ProcessEmailHandler"/>. Decide o destino da mensagem:
/// <list type="bullet">
/// <item>Sent, Failed, Skipped: ACK (o resultado já está no banco).</item>
/// <item>NotFound ou mensagem inválida: Reject sem requeue (vai para a DLQ).</item>
/// <item>Exceção (ex.: banco fora): Nack com requeue; o x-delivery-limit evita loop infinito.</item>
/// </list>
/// </summary>
public sealed class RabbitMqEmailConsumer(
    RabbitMqConnectionProvider connectionProvider,
    RabbitMqOptions options,
    IServiceScopeFactory scopeFactory,
    ILogger<RabbitMqEmailConsumer> logger) : IAsyncDisposable
{
    // Cancelado só se o desligamento estourar o prazo: aí os envios em andamento são abortados.
    private readonly CancellationTokenSource _abort = new();
    private IChannel? _channel;
    private string? _consumerTag;
    private int _inFlight;
    private volatile bool _stopping;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _stopping = false;
        var connection = await connectionProvider.GetConnectionAsync(cancellationToken);

        // Canal próprio do consumidor (sem publisher confirms). A concorrência de
        // dispatch define quantos ReceivedAsync rodam em paralelo neste canal.
        _channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: false,
                publisherConfirmationTrackingEnabled: false,
                consumerDispatchConcurrency: options.ConsumerConcurrency),
            cancellationToken);

        await RabbitMqTopology.DeclareAsync(_channel, options.DeliveryLimit, cancellationToken);

        // Prefetch: no máximo N mensagens entregues e ainda sem ACK neste consumidor.
        await _channel.BasicQosAsync(prefetchSize: 0, prefetchCount: options.PrefetchCount, global: false,
            cancellationToken);

        var consumer = new AsyncEventingBasicConsumer(_channel);
        consumer.ReceivedAsync += OnReceivedAsync;
        _consumerTag = await _channel.BasicConsumeAsync(RabbitMqTopology.SendQueue, autoAck: false, consumer,
            cancellationToken);

        logger.LogInformation(
            "Consumidor da fila {Queue} iniciado (prefetch {Prefetch}, concorrência {Concurrency}).",
            RabbitMqTopology.SendQueue, options.PrefetchCount, options.ConsumerConcurrency);
    }

    /// <summary>
    /// Desligamento gracioso: para de receber, espera as mensagens em
    /// andamento (até o prazo do host) e fecha o canal. Mensagens sem ACK
    /// voltam para a fila e serão entregues a outra instância.
    /// </summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        if (_channel is null)
            return;

        try
        {
            if (_channel.IsOpen && _consumerTag is not null)
                await _channel.BasicCancelAsync(_consumerTag, cancellationToken: cancellationToken);

            while (Volatile.Read(ref _inFlight) > 0)
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Prazo de desligamento esgotado com {Count} mensagem(ns) em andamento; abortando.",
                Volatile.Read(ref _inFlight));
            await _abort.CancelAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao cancelar o consumidor.");
        }

        await CloseChannelAsync();
        logger.LogInformation("Consumidor da fila {Queue} parado.", RabbitMqTopology.SendQueue);
    }

    private async Task OnReceivedAsync(object sender, BasicDeliverEventArgs delivery)
    {
        var channel = ((AsyncEventingBasicConsumer)sender).Channel;
        Interlocked.Increment(ref _inFlight);
        try
        {
            // Já desligando: não processa nem confirma. Ao fechar o canal, a mensagem volta para a fila.
            if (_stopping)
                return;

            var message = TryDeserialize(delivery.Body.Span);
            var correlationId = delivery.BasicProperties.CorrelationId ?? message?.CorrelationId.ToString();

            // Propriedades do escopo entram em todos os logs desta mensagem,
            // inclusive os do ProcessEmailHandler (o escopo flui via AsyncLocal).
            using var logScope = logger.BeginScope(new Dictionary<string, object?>
            {
                ["CorrelationId"] = correlationId,
                ["MessageId"] = delivery.BasicProperties.MessageId,
                ["EmailId"] = message?.EmailId
            });

            if (message is null || message.EmailId == Guid.Empty)
            {
                logger.LogWarning("Mensagem {MessageId} inválida; enviada para a DLQ.",
                    delivery.BasicProperties.MessageId);
                await TryAsync(() => channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false));
                return;
            }

            await ProcessAsync(channel, delivery, message);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    private async Task ProcessAsync(IChannel channel, BasicDeliverEventArgs delivery, SendEmailMessage message)
    {
        ProcessEmailOutcome outcome;
        try
        {
            // Escopo de DI por mensagem: DbContext e repositórios são scoped e não são thread-safe.
            await using var scope = scopeFactory.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetRequiredService<ProcessEmailHandler>();
            outcome = await handler.HandleAsync(message.EmailId, _abort.Token);
        }
        catch (OperationCanceledException) when (_abort.IsCancellationRequested)
        {
            return; // desligamento forçado: sem ACK, a mensagem volta para a fila
        }
        catch (Exception ex)
        {
            // Falha de infraestrutura (banco, rede). Devolve para a fila; após
            // x-delivery-limit entregas, o broker manda para a DLQ. A espera antes
            // do Nack evita gastar as entregas em segundos enquanto o banco volta.
            logger.LogError(ex, "Falha ao processar a mensagem; devolvida à fila em {Delay} (redelivered={Redelivered}).",
                options.RequeueDelay, delivery.Redelivered);
            try
            {
                await Task.Delay(options.RequeueDelay, _abort.Token);
            }
            catch (OperationCanceledException)
            {
                return; // desligamento forçado: sem ACK, a mensagem volta para a fila de qualquer forma
            }
            await TryAsync(() => channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: true));
            return;
        }

        if (outcome == ProcessEmailOutcome.NotFound)
            await TryAsync(() => channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false));
        else
            await TryAsync(() => channel.BasicAckAsync(delivery.DeliveryTag, multiple: false));
    }

    private static SendEmailMessage? TryDeserialize(ReadOnlySpan<byte> body)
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

    /// <summary>
    /// ACK/Nack podem falhar se o canal caiu durante o processamento. Não há o
    /// que fazer: o broker reentrega a mensagem, e o handler idempotente descarta.
    /// </summary>
    private async Task TryAsync(Func<ValueTask> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Não foi possível confirmar a mensagem; ela será reentregue.");
        }
    }

    private async Task CloseChannelAsync()
    {
        if (_channel is null)
            return;
        try
        {
            if (_channel.IsOpen)
                await _channel.CloseAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Falha ao fechar o canal do consumidor.");
        }
        await _channel.DisposeAsync();
        _channel = null;
    }

    public async ValueTask DisposeAsync()
    {
        await CloseChannelAsync();
        _abort.Dispose();
    }
}
