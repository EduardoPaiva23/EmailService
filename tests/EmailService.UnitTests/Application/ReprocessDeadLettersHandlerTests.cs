using EmailService.Application.Abstractions.Messaging;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.ReprocessDeadLetters;
using EmailService.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;

namespace EmailService.UnitTests.Application;

public class ReprocessDeadLettersHandlerTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly InMemoryStore _store = new();
    private readonly FakeDeadLetterQueue _dlq = new();

    private ReprocessDeadLettersHandler Handler() =>
        new(_dlq, _store, NullLogger<ReprocessDeadLettersHandler>.Instance);

    private Email SeedEmail(bool sent = false)
    {
        var email = Email.Create(Guid.NewGuid(), Guid.NewGuid(), "a@example.com", "Assunto", "Corpo", false, 5, T0);
        if (sent)
        {
            email.StartProcessing(T0, T0.AddMinutes(1));
            email.MarkSent(T0, "id");
        }
        _store.Emails.Add(email);
        return email;
    }

    private static string MessageFor(Guid emailId) => new SendEmailMessage(emailId, Guid.NewGuid(), T0).ToJson();

    [Fact]
    public async Task DecidesEachMessageAgainstTheDatabase()
    {
        var pending = SeedEmail();
        var sent = SeedEmail(sent: true);
        _dlq.Enqueue(MessageFor(pending.Id));          // Requeue
        _dlq.Enqueue(MessageFor(sent.Id));             // Discard
        _dlq.Enqueue(MessageFor(Guid.NewGuid()));      // Keep: e-mail não existe
        _dlq.Enqueue("{ isto não é json");             // Keep: ilegível
        _dlq.Enqueue(MessageFor(pending.Id), type: "OutroTipo"); // Keep: tipo desconhecido

        var result = await Handler().HandleAsync(maxMessages: 100);

        Assert.Equal(new DeadLetterReprocessResult(Requeued: 1, Discarded: 1, Kept: 3), result);
        Assert.Contains(pending.Id.ToString(), Assert.Single(_dlq.Requeued));
        Assert.Equal(3, _dlq.Count); // as mantidas continuam na DLQ
        Assert.Equal(0, _dlq.InFlight); // toda mensagem lida recebeu uma ação
    }

    [Fact]
    public async Task KeptMessages_AreNotReadTwiceInTheSameRun()
    {
        _dlq.Enqueue("ilegível 1");
        _dlq.Enqueue("ilegível 2");

        var result = await Handler().HandleAsync(maxMessages: 100);

        // Sem o limite do total inicial, o loop leria as mantidas para sempre.
        Assert.Equal(2, result.Kept);
        Assert.Equal(2, _dlq.Received);
    }

    [Fact]
    public async Task RespectsMaxMessages()
    {
        var pending = SeedEmail();
        for (var i = 0; i < 5; i++)
            _dlq.Enqueue(MessageFor(pending.Id));

        var result = await Handler().HandleAsync(maxMessages: 2);

        Assert.Equal(2, result.Total);
        Assert.Equal(3, _dlq.Count);
    }

    [Fact]
    public async Task EmptyQueue_DoesNothing()
    {
        var result = await Handler().HandleAsync(maxMessages: 10);

        Assert.Equal(0, result.Total);
    }

    private sealed class FakeDeadLetterQueue : IDeadLetterQueue
    {
        private readonly Queue<DeadLetter> _queue = new();
        private readonly HashSet<ulong> _inFlight = [];
        private ulong _nextTag;

        public List<string> Requeued { get; } = [];
        public int Count => _queue.Count;
        public int InFlight => _inFlight.Count;
        public int Received { get; private set; }

        public void Enqueue(string body, string? type = SendEmailMessage.Type) =>
            _queue.Enqueue(new DeadLetter(++_nextTag, Guid.NewGuid().ToString(), type, body, "rejected"));

        public Task<uint> CountAsync(CancellationToken ct) => Task.FromResult((uint)_queue.Count);

        public Task<DeadLetter?> ReceiveAsync(CancellationToken ct)
        {
            if (!_queue.TryDequeue(out var message))
                return Task.FromResult<DeadLetter?>(null);
            _inFlight.Add(message.DeliveryTag);
            Received++;
            return Task.FromResult<DeadLetter?>(message);
        }

        public Task RequeueAsync(DeadLetter message, CancellationToken ct)
        {
            Settle(message);
            Requeued.Add(message.Body);
            return Task.CompletedTask;
        }

        public Task DiscardAsync(DeadLetter message, CancellationToken ct)
        {
            Settle(message);
            return Task.CompletedTask;
        }

        public Task KeepAsync(DeadLetter message, CancellationToken ct)
        {
            Settle(message);
            _queue.Enqueue(message with { DeliveryTag = ++_nextTag }); // vai para o fim
            return Task.CompletedTask;
        }

        private void Settle(DeadLetter message)
        {
            if (!_inFlight.Remove(message.DeliveryTag))
                throw new InvalidOperationException("Ação dupla ou mensagem não recebida.");
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
