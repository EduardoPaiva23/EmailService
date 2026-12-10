using EmailService.Infrastructure.Messaging;

namespace EmailService.Worker.HostedServices;

/// <summary>
/// Liga o <see cref="RabbitMqEmailConsumer"/> ao ciclo de vida do Worker.
/// Se o broker estiver fora na subida, tenta de novo até conseguir.
/// </summary>
public sealed class EmailConsumerService(
    RabbitMqEmailConsumer consumer,
    ILogger<EmailConsumerService> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await consumer.StartAsync(stoppingToken);
                return; // a partir daqui, as mensagens chegam pelo evento do consumidor
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Não foi possível iniciar o consumidor; nova tentativa em {Delay}.", RetryDelay);
                await consumer.StopAsync(CancellationToken.None); // descarta canal parcial, se houver
                try { await Task.Delay(RetryDelay, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // O token do host expira no fim do prazo de desligamento (HostOptions.ShutdownTimeout).
        await consumer.StopAsync(cancellationToken);
        await base.StopAsync(cancellationToken);
    }
}
