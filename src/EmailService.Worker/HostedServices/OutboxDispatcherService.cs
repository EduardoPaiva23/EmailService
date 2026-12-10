using EmailService.Application.Messaging;

namespace EmailService.Worker.HostedServices;

/// <summary>
/// Executa o <see cref="OutboxDispatcher"/> em loop durante toda a vida do Worker.
/// </summary>
public sealed class OutboxDispatcherService(
    IServiceScopeFactory scopeFactory,
    OutboxDispatcherOptions options,
    ILogger<OutboxDispatcherService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "Outbox Dispatcher iniciado (instância {InstanceId}, lote {BatchSize}, intervalo {PollInterval}).",
            options.InstanceId, options.BatchSize, options.PollInterval);

        while (!stoppingToken.IsCancellationRequested)
        {
            var published = 0;
            try
            {
                // DbContext é scoped: um escopo novo por varredura, nunca um para a vida toda do processo.
                await using var scope = scopeFactory.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                published = await dispatcher.DispatchBatchAsync(stoppingToken);

                if (published > 0)
                    logger.LogInformation("{Count} evento(s) publicados.", published);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // desligamento normal
            }
            catch (Exception ex)
            {
                // Ex.: banco indisponível. O loop não pode morrer: tenta de novo no próximo ciclo.
                logger.LogError(ex, "Falha na varredura da Outbox.");
            }

            // Lote cheio: provavelmente há mais pendentes, segue sem esperar.
            if (published < options.BatchSize)
            {
                try { await Task.Delay(options.PollInterval, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }

        logger.LogInformation("Outbox Dispatcher parado.");
    }
}
