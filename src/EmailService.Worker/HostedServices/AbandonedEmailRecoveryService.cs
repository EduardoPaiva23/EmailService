using EmailService.Application.UseCases.RecoverAbandonedEmails;

namespace EmailService.Worker.HostedServices;

/// <summary>Devolve para Pending os e-mails presos em Processing com o lease vencido.</summary>
public sealed class AbandonedEmailRecoveryService(
    IServiceScopeFactory scopeFactory,
    RecoveryOptions options,
    ILogger<AbandonedEmailRecoveryService> logger) : PeriodicJobService(logger)
{
    protected override string JobName => "Recuperação de e-mails abandonados";
    protected override TimeSpan Interval => options.Interval;

    protected override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<Guid> ids;
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            ids = await scope.ServiceProvider.GetRequiredService<RecoverAbandonedEmailsHandler>()
                .FindAbandonedAsync(options.BatchSize, cancellationToken);
        }

        var recovered = 0;
        foreach (var id in ids)
        {
            // Escopo (e DbContext) novo por e-mail: um conflito não contamina os próximos.
            await using var scope = scopeFactory.CreateAsyncScope();
            if (await scope.ServiceProvider.GetRequiredService<RecoverAbandonedEmailsHandler>()
                    .RecoverAsync(id, cancellationToken))
                recovered++;
        }

        if (recovered > 0)
            logger.LogWarning("{Count} e-mail(s) recuperado(s) de Processing abandonado.", recovered);
    }
}
