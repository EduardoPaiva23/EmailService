using EmailService.Application.Abstractions.Messaging;
using EmailService.Application.Messaging;
using EmailService.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EmailService.UnitTests.Application;

public partial class OutboxDispatcherTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly OutboxDispatcherOptions Options = new()
    {
        BatchSize = 10,
        LeaseDuration = TimeSpan.FromSeconds(30),
        InstanceId = "worker-a"
    };

    private readonly FakeOutboxStore _store = new();
    private readonly FakePublisher _publisher = new();
    private readonly FakeTimeProvider _clock = new(Start);

    private OutboxDispatcher Dispatcher() =>
        new(_store, _publisher, _clock, Options, NullLogger<OutboxDispatcher>.Instance);

    private static OutboxMessage Event(Guid? correlationId = null)
    {
        var now = Start.UtcDateTime;
        var message = new SendEmailMessage(Guid.NewGuid(), correlationId ?? Guid.NewGuid(), now);
        return OutboxMessage.Create(SendEmailMessage.Type, message.ToJson(), now, now);
    }

    [Fact]
    public async Task ClaimsWithInstanceLeaseAndBatchSize()
    {
        await Dispatcher().DispatchBatchAsync();

        var claim = Assert.Single(_store.Claims);
        Assert.Equal("worker-a", claim.LockedBy);
        Assert.Equal(10, claim.BatchSize);
        Assert.Equal(Start.UtcDateTime, claim.Now);
        Assert.Equal(Start.UtcDateTime.AddSeconds(30), claim.LockedUntil);
    }

    [Fact]
    public async Task PublishesEachClaimedEventAndMarksItPublished()
    {
        var a = Event();
        var b = Event();
        _store.Pending.AddRange([a, b]);

        var published = await Dispatcher().DispatchBatchAsync();

        Assert.Equal(2, published.Published);
        Assert.Equal([a.Id, b.Id], _publisher.Published.Select(m => m.MessageId));
        Assert.Equal([a.Id, b.Id], _store.MarkedPublished.Select(m => m.Id));
        Assert.All(_store.MarkedPublished, m => Assert.Equal("worker-a", m.LockedBy));
        Assert.Empty(_store.MarkedFailed);
    }

    [Fact]
    public async Task OutgoingMessageCarriesTypePayloadAndCorrelationId()
    {
        var correlationId = Guid.NewGuid();
        var e = Event(correlationId);
        _store.Pending.Add(e);

        await Dispatcher().DispatchBatchAsync();

        var message = Assert.Single(_publisher.Published);
        Assert.Equal(e.Id, message.MessageId);
        Assert.Equal(SendEmailMessage.Type, message.Type);
        Assert.Equal(e.Payload, message.Payload);
        Assert.Equal(correlationId, message.CorrelationId);
    }

    [Fact]
    public async Task PayloadWithoutCorrelationId_IsPublishedWithoutIt()
    {
        var e = OutboxMessage.Create("OutroEvento", "{\"x\":1}", Start.UtcDateTime, Start.UtcDateTime);
        _store.Pending.Add(e);

        await Dispatcher().DispatchBatchAsync();

        Assert.Null(Assert.Single(_publisher.Published).CorrelationId);
    }

    [Fact]
    public async Task PublishFailure_RecordsErrorAndContinuesWithTheRest()
    {
        var failing = Event();
        var ok = Event();
        _store.Pending.AddRange([failing, ok]);
        _publisher.FailFor.Add(failing.Id);

        var published = await Dispatcher().DispatchBatchAsync();

        Assert.Equal(1, published.Published);
        var failure = Assert.Single(_store.MarkedFailed);
        Assert.Equal(failing.Id, failure.Id);
        Assert.Equal("worker-a", failure.LockedBy);
        Assert.Contains("broker indisponível", failure.Error);
        Assert.Equal([ok.Id], _store.MarkedPublished.Select(m => m.Id));
    }

    [Fact]
    public async Task EmptyBatch_PublishesNothing()
    {
        var published = await Dispatcher().DispatchBatchAsync();

        Assert.Equal(0, published.Published);
        Assert.False(published.AllFailed);
        Assert.Empty(_publisher.Published);
    }

    // ---------- espera entre varreduras ----------

    private static readonly OutboxDispatcherOptions PollOptions = new()
    {
        BatchSize = 100,
        PollInterval = TimeSpan.FromSeconds(1),
        MaxFailureBackoff = TimeSpan.FromSeconds(30)
    };

    [Fact]
    public void FullBatch_ScansAgainImmediately()
    {
        Assert.Equal(TimeSpan.Zero,
            OutboxDispatcher.DelayBeforeNextScan(new OutboxDispatchResult(100, 100), 0, PollOptions));
    }

    [Fact]
    public void PartialOrEmptyBatch_WaitsThePollInterval()
    {
        Assert.Equal(TimeSpan.FromSeconds(1),
            OutboxDispatcher.DelayBeforeNextScan(new OutboxDispatchResult(3, 3), 0, PollOptions));
        Assert.Equal(TimeSpan.FromSeconds(1),
            OutboxDispatcher.DelayBeforeNextScan(new OutboxDispatchResult(0, 0), 0, PollOptions));
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 4)]
    [InlineData(4, 16)]
    [InlineData(5, 30)] // 32 s, limitado a 30
    [InlineData(100, 30)]
    public void ConsecutiveFailedScans_BackOffExponentially(int failures, int expectedSeconds)
    {
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds),
            OutboxDispatcher.DelayBeforeNextScan(new OutboxDispatchResult(100, 0), failures, PollOptions));
    }

    [Fact]
    public void AllFailed_OnlyWhenThereWereEventsAndNoneWasPublished()
    {
        Assert.True(new OutboxDispatchResult(5, 0).AllFailed);
        Assert.False(new OutboxDispatchResult(5, 1).AllFailed);
        Assert.False(new OutboxDispatchResult(0, 0).AllFailed);
    }

    private sealed class FakeOutboxStore : IOutboxStore
    {
        public List<OutboxMessage> Pending { get; } = [];
        public List<(string LockedBy, int BatchSize, DateTime Now, DateTime LockedUntil)> Claims { get; } = [];
        public List<(Guid Id, string LockedBy)> MarkedPublished { get; } = [];
        public List<(Guid Id, string LockedBy, string Error)> MarkedFailed { get; } = [];

        public Task<IReadOnlyList<OutboxMessage>> ClaimBatchAsync(
            string lockedBy, int batchSize, DateTime now, DateTime lockedUntil, CancellationToken ct)
        {
            Claims.Add((lockedBy, batchSize, now, lockedUntil));
            IReadOnlyList<OutboxMessage> batch = Pending.Take(batchSize).ToList();
            return Task.FromResult(batch);
        }

        public Task<bool> MarkPublishedAsync(Guid id, string lockedBy, DateTime publishedAt, CancellationToken ct)
        {
            MarkedPublished.Add((id, lockedBy));
            return Task.FromResult(true);
        }

        public Task MarkFailedAsync(Guid id, string lockedBy, string error, CancellationToken ct)
        {
            MarkedFailed.Add((id, lockedBy, error));
            return Task.CompletedTask;
        }

        public Task<OutboxBacklog> GetBacklogAsync(DateTime now, CancellationToken ct) =>
            Task.FromResult(new OutboxBacklog(0, null));
    }

    private sealed class FakePublisher : IMessagePublisher
    {
        public List<OutgoingMessage> Published { get; } = [];
        public HashSet<Guid> FailFor { get; } = [];

        public Task PublishAsync(OutgoingMessage message, CancellationToken ct)
        {
            if (FailFor.Contains(message.MessageId))
                throw new InvalidOperationException("broker indisponível");
            Published.Add(message);
            return Task.CompletedTask;
        }
    }
}
