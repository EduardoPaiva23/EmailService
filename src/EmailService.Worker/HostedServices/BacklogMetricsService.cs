using EmailService.Application.Abstractions.Messaging;
using EmailService.Application.Diagnostics;
using EmailService.Infrastructure.Messaging;

namespace EmailService.Worker.HostedServices;

public sealed class BacklogMetricsOptions
{
    public const string SectionName = "BacklogMetrics";

    /// <summary>
    /// Intervalo entre medições. Os gauges devolvem a última medição, então
    /// o painel enxerga o backlog com até este atraso.
    /// </summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// Mede o backlog (filas e Outbox) e atualiza os gauges de
/// <see cref="EmailMetrics"/>.
/// <para>
/// Por que não medir dentro do callback do gauge: o callback roda na thread
/// do exportador, a cada coleta, e precisa ser rápido e síncrono. Ir ao
/// banco e ao broker ali travaria a exportação de todas as métricas.
/// </para>
/// <para>
/// Com várias instâncias do Worker, todas reportam o mesmo backlog: no
/// painel, agregue com <c>max</c>, não com <c>sum</c>.
/// </para>
/// </summary>
public sealed class BacklogMetricsService(
    IServiceScopeFactory scopeFactory,
    RabbitMqQueueInspector queues,
    EmailMetrics metrics,
    TimeProvider timeProvider,
    BacklogMetricsOptions options,
    ILogger<BacklogMetricsService> logger) : PeriodicJobService(logger)
{
    private QueueDepths _lastDepths = new(0, 0);

    protected override string JobName => "Métricas de backlog";
    protected override TimeSpan Interval => options.Interval;

    protected override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        OutboxBacklog outbox;
        await using (var scope = scopeFactory.CreateAsyncScope())
            outbox = await scope.ServiceProvider.GetRequiredService<IOutboxStore>().GetBacklogAsync(now, cancellationToken);

        try
        {
            _lastDepths = await queues.GetDepthsAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Broker fora: mantém a última leitura das filas. O problema já
            // aparece no health check e no backlog da Outbox, que vai crescer.
            logger.LogDebug(ex, "Profundidade das filas indisponível; mantida a última leitura.");
        }

        var oldestAge = outbox.OldestAvailableAt is { } oldest ? now - oldest : TimeSpan.Zero;
        metrics.UpdateBacklog(new BacklogSnapshot(
            _lastDepths.SendQueue, _lastDepths.DeadLetterQueue, outbox.Pending,
            oldestAge < TimeSpan.Zero ? TimeSpan.Zero : oldestAge));
    }
}
