using EmailService.Application.Abstractions.Persistence;
using EmailService.Application.UseCases.DataRetention;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EmailService.UnitTests.Application;

public class DataRetentionHandlerTests
{
    private static readonly DateTimeOffset Start = new(2026, 6, 1, 3, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _clock = new(Start);
    private readonly RecordingStore _store = new();

    private DataRetentionHandler Handler(int batchSize = 100) => new(_store,
        new DataRetentionOptions
        {
            BatchSize = batchSize,
            PauseBetweenBatches = TimeSpan.Zero,
            PublishedOutboxRetention = TimeSpan.FromDays(7),
            EmailRetention = TimeSpan.FromDays(90)
        },
        _clock, NullLogger<DataRetentionHandler>.Instance);

    [Fact]
    public async Task UsesTheConfiguredCutoffs()
    {
        await Handler().RunAsync();

        Assert.Equal(Start.UtcDateTime.AddDays(-7), _store.OutboxCutoff);
        Assert.Equal(Start.UtcDateTime, _store.KeysNow);
        Assert.Equal(Start.UtcDateTime.AddDays(-90), _store.EmailsCutoff);
    }

    [Fact]
    public async Task DeletesInBatches_UntilABatchComesBackIncomplete()
    {
        _store.OutboxRemaining = 250;
        _store.EmailsRemaining = 100;

        var result = await Handler(batchSize: 100).RunAsync();

        Assert.Equal(new DataRetentionResult(250, 0, 100), result);
        Assert.Equal(3, _store.OutboxCalls);  // 100 + 100 + 50
        Assert.Equal(2, _store.EmailsCalls);  // 100 + 0: só um lote incompleto prova que acabou
        Assert.All(_store.BatchSizes, size => Assert.Equal(100, size));
    }

    [Fact]
    public async Task NothingToDelete_MakesOneCallPerTable()
    {
        var result = await Handler().RunAsync();

        Assert.Equal(0, result.Total);
        Assert.Equal(1, _store.OutboxCalls);
        Assert.Equal(1, _store.KeysCalls);
        Assert.Equal(1, _store.EmailsCalls);
    }

    private sealed class RecordingStore : IDataRetentionStore
    {
        public int OutboxRemaining, KeysRemaining, EmailsRemaining;
        public int OutboxCalls, KeysCalls, EmailsCalls;
        public DateTime OutboxCutoff, KeysNow, EmailsCutoff;
        public List<int> BatchSizes { get; } = [];

        public Task<int> DeletePublishedOutboxMessagesAsync(DateTime before, int batchSize, CancellationToken ct)
        {
            OutboxCalls++;
            OutboxCutoff = before;
            return Take(ref OutboxRemaining, batchSize);
        }

        public Task<int> DeleteExpiredIdempotencyKeysAsync(DateTime now, int batchSize, CancellationToken ct)
        {
            KeysCalls++;
            KeysNow = now;
            return Take(ref KeysRemaining, batchSize);
        }

        public Task<int> DeleteFinishedEmailsAsync(DateTime before, int batchSize, CancellationToken ct)
        {
            EmailsCalls++;
            EmailsCutoff = before;
            return Take(ref EmailsRemaining, batchSize);
        }

        private Task<int> Take(ref int remaining, int batchSize)
        {
            BatchSizes.Add(batchSize);
            var deleted = Math.Min(remaining, batchSize);
            remaining -= deleted;
            return Task.FromResult(deleted);
        }
    }
}
