namespace EmailService.Worker.HostedServices;

/// <summary>
/// Base para jobs periódicos: roda <see cref="RunOnceAsync"/> ao iniciar e
/// depois a cada <see cref="Interval"/>. Uma falha é registrada e o job
/// segue no próximo ciclo; ele nunca derruba o Worker.
/// </summary>
public abstract class PeriodicJobService(ILogger logger) : BackgroundService
{
    protected abstract string JobName { get; }
    protected abstract TimeSpan Interval { get; }
    protected abstract Task RunOnceAsync(CancellationToken cancellationToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("{Job} iniciado (intervalo {Interval}).", JobName, Interval);

        // PeriodicTimer mede o intervalo entre disparos, não depois do fim de cada execução.
        using var timer = new PeriodicTimer(Interval);
        try
        {
            do
            {
                try
                {
                    await RunOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Falha na execução de {Job}; nova tentativa no próximo ciclo.", JobName);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // desligamento normal
        }

        logger.LogInformation("{Job} parado.", JobName);
    }
}
