using EmailService.Application.Abstractions.Persistence;
using Microsoft.Extensions.Logging;

namespace EmailService.Application.UseCases.DataRetention;

/// <summary>Seção de configuração <c>DataRetention</c> (prazos da seção 5 do roadmap).</summary>
public sealed class DataRetentionOptions
{
    public const string SectionName = "DataRetention";

    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(1);

    /// <summary>Linhas por DELETE. Lotes pequenos seguram locks por pouco tempo.</summary>
    public int BatchSize { get; init; } = 1000;

    /// <summary>Pausa entre lotes, para dar folga ao banco.</summary>
    public TimeSpan PauseBetweenBatches { get; init; } = TimeSpan.FromMilliseconds(100);

    public TimeSpan PublishedOutboxRetention { get; init; } = TimeSpan.FromDays(7);
    public TimeSpan EmailRetention { get; init; } = TimeSpan.FromDays(90);
}

public sealed record DataRetentionResult(int OutboxMessages, int IdempotencyKeys, int Emails)
{
    public int Total => OutboxMessages + IdempotencyKeys + Emails;
}

/// <summary>Uma passada de limpeza: apaga em lotes até não sobrar nada vencido.</summary>
public sealed class DataRetentionHandler(
    IDataRetentionStore store,
    DataRetentionOptions options,
    TimeProvider timeProvider,
    ILogger<DataRetentionHandler> logger)
{
    public async Task<DataRetentionResult> RunAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;

        var outbox = await DeleteInBatchesAsync(
            ct => store.DeletePublishedOutboxMessagesAsync(now - options.PublishedOutboxRetention, options.BatchSize, ct),
            cancellationToken);
        var keys = await DeleteInBatchesAsync(
            ct => store.DeleteExpiredIdempotencyKeysAsync(now, options.BatchSize, ct),
            cancellationToken);
        var emails = await DeleteInBatchesAsync(
            ct => store.DeleteFinishedEmailsAsync(now - options.EmailRetention, options.BatchSize, ct),
            cancellationToken);

        var result = new DataRetentionResult(outbox, keys, emails);
        if (result.Total > 0)
            logger.LogInformation(
                "Limpeza: {Outbox} evento(s) da Outbox, {Keys} chave(s) de idempotência e {Emails} e-mail(s) removidos.",
                outbox, keys, emails);
        return result;
    }

    private async Task<int> DeleteInBatchesAsync(Func<CancellationToken, Task<int>> deleteBatch,
        CancellationToken cancellationToken)
    {
        var total = 0;
        while (true)
        {
            var deleted = await deleteBatch(cancellationToken);
            total += deleted;

            // Lote incompleto: não sobrou nada vencido.
            if (deleted < options.BatchSize)
                return total;

            if (options.PauseBetweenBatches > TimeSpan.Zero)
                await Task.Delay(options.PauseBetweenBatches, timeProvider, cancellationToken);
        }
    }
}
