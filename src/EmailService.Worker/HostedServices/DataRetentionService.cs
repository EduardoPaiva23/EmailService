using EmailService.Application.UseCases.DataRetention;

namespace EmailService.Worker.HostedServices;

/// <summary>Remove periodicamente os dados vencidos (seção 5 do roadmap).</summary>
public sealed class DataRetentionService(
    IServiceScopeFactory scopeFactory,
    DataRetentionOptions options,
    ILogger<DataRetentionService> logger) : PeriodicJobService(logger)
{
    protected override string JobName => "Limpeza de dados (retenção)";
    protected override TimeSpan Interval => options.Interval;

    protected override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DataRetentionHandler>().RunAsync(cancellationToken);
    }
}
