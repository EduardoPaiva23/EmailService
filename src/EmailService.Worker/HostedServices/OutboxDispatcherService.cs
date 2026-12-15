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

        var consecutiveFailedScans = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var result = default(OutboxDispatchResult);
            try
            {
                // DbContext é scoped: um escopo novo por varredura, nunca um para a vida toda do processo.
                await using var scope = scopeFactory.CreateAsyncScope();
                var dispatcher = scope.ServiceProvider.GetRequiredService<OutboxDispatcher>();
                result = await dispatcher.DispatchBatchAsync(stoppingToken);

                if (result.Published > 0)
                    logger.LogInformation("{Count} evento(s) publicados.", result.Published);
                consecutiveFailedScans = result.AllFailed ? consecutiveFailedScans + 1 : 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break; // desligamento normal
            }
            catch (Exception ex)
            {
                // Ex.: banco indisponível. O loop não pode morrer: tenta de novo, com backoff.
                consecutiveFailedScans++;
                logger.LogError(ex, "Falha na varredura da Outbox.");
            }

            var delay = OutboxDispatcher.DelayBeforeNextScan(result, consecutiveFailedScans, options);
            if (consecutiveFailedScans > 0)
                logger.LogWarning("{Failures} varredura(s) seguidas sem publicar; próxima em {Delay}.",
                    consecutiveFailedScans, delay);

            if (delay > TimeSpan.Zero)
            {
                try { await Task.Delay(delay, stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }

        logger.LogInformation("Outbox Dispatcher parado.");
    }
}
