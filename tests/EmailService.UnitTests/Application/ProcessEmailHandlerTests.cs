using System.Text.Json;
using EmailService.Application.Abstractions.EmailSending;
using EmailService.Application.Exceptions;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.ProcessEmail;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EmailService.UnitTests.Application;

public partial class ProcessEmailHandlerTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime Now = Start.UtcDateTime;
    private static readonly EmailProcessingOptions Options = new()
    {
        LockDuration = TimeSpan.FromMinutes(2),
        WorkerId = "worker-1"
    };

    private readonly InMemoryStore _store = new();
    private readonly FakeTimeProvider _clock = new(Start);
    private readonly ScriptedSender _sender = new();
    private readonly ScriptedAvailability _availability = new();
    private readonly TestMetrics _metrics = new();
    private RetryOptions _retry = new() { BaseDelay = TimeSpan.FromSeconds(30), MaxDelay = TimeSpan.FromMinutes(5) };

    // Jitter fixo em 1.0: o atraso é o valor cheio, e os testes ficam determinísticos.
    private ProcessEmailHandler Handler() => new(
        _store, _store, _store, _sender, _availability, new RetryBackoff(_retry, random: () => 1.0),
        _clock, Options, _metrics.Metrics, NullLogger<ProcessEmailHandler>.Instance);

    private Email SeedPending(int maxAttempts = 5)
    {
        var email = Email.Create(Guid.NewGuid(), Guid.NewGuid(), "a@example.com", "Assunto", "<p>Oi</p>", true,
            maxAttempts, Now);
        _store.Emails.Add(email);
        return email;
    }

    private static EmailSendResult Failure(EmailSendStatus status) =>
        new(status, ProviderMessageId: null, SmtpStatusCode: 451, Error: "falhou");

    // ---------- sucesso ----------

    [Fact]
    public async Task PendingEmail_IsSentAndAttemptRecorded()
    {
        var email = SeedPending();
        _sender.Next = EmailSendResult.Success("prov-123");

        var outcome = await Handler().HandleAsync(email.Id);

        Assert.Equal(ProcessEmailOutcome.Sent, outcome);
        Assert.Equal(EmailStatus.Sent, email.Status);
        Assert.Equal("prov-123", email.ProviderMessageId);
        Assert.Equal(1, email.Attempts);

        var attempt = Assert.Single(_store.Attempts);
        Assert.Equal(email.Id, attempt.EmailId);
        Assert.Equal(1, attempt.AttemptNumber);
        Assert.Equal("worker-1", attempt.WorkerId);
        Assert.Equal(AttemptOutcome.Success, attempt.Outcome);
        Assert.NotNull(attempt.FinishedAt);
        Assert.Empty(_store.Outbox);

        // Duas gravações: Processing + tentativa aberta, depois o resultado.
        Assert.Equal(2, _store.SaveCount);
    }

    [Fact]
    public async Task SenderReceivesEmailContent()
    {
        var email = SeedPending();

        await Handler().HandleAsync(email.Id);

        var sent = Assert.Single(_sender.Received);
        Assert.Equal(email.Id, sent.EmailId);
        Assert.Equal("a@example.com", sent.To);
        Assert.Equal("Assunto", sent.Subject);
        Assert.Equal("<p>Oi</p>", sent.Body);
        Assert.True(sent.IsHtml);
    }

    [Fact]
    public async Task EmailIsProcessingWithLeaseWhileSenderRuns()
    {
        var email = SeedPending();
        _sender.OnSend = () =>
        {
            Assert.Equal(EmailStatus.Processing, email.Status);
            Assert.Equal(Now.AddMinutes(2), email.LockedUntil);
            // A tentativa já foi gravada antes de chamar o provedor.
            Assert.Equal(1, _store.SaveCount);
            Assert.Single(_store.Attempts);
        };

        await Handler().HandleAsync(email.Id);
    }

    // ---------- retry ----------

    [Fact]
    public async Task TransientError_WithAttemptsRemaining_SchedulesRetryThroughTheOutbox()
    {
        var email = SeedPending();
        _sender.Next = Failure(EmailSendStatus.TransientError);

        var outcome = await Handler().HandleAsync(email.Id);

        Assert.Equal(ProcessEmailOutcome.RetryScheduled, outcome);
        Assert.Equal(EmailStatus.Pending, email.Status);
        Assert.Equal(1, email.Attempts);
        Assert.Equal("falhou", email.LastError);
        Assert.Equal(Now.AddSeconds(30), email.NextAttemptAt);

        var attempt = Assert.Single(_store.Attempts);
        Assert.Equal(AttemptOutcome.TransientError, attempt.Outcome);
        Assert.Equal(451, attempt.SmtpStatusCode);

        // O reagendamento é um novo evento na Outbox, disponível só no futuro.
        var retry = Assert.Single(_store.Outbox);
        Assert.Equal(SendEmailMessage.Type, retry.Type);
        Assert.Equal(email.NextAttemptAt, retry.AvailableAt);
        var payload = JsonSerializer.Deserialize<SendEmailMessage>(retry.Payload, SendEmailMessage.JsonOptions)!;
        Assert.Equal(email.Id, payload.EmailId);
        Assert.Equal(email.CorrelationId, payload.CorrelationId);
    }

    [Fact]
    public async Task ConsecutiveTransientErrors_DoubleTheDelay_UpToTheMaximum()
    {
        var email = SeedPending(maxAttempts: 10);
        _sender.Next = Failure(EmailSendStatus.TransientError);

        var delays = new List<TimeSpan>();
        for (var i = 0; i < 6; i++)
        {
            await Handler().HandleAsync(email.Id);
            delays.Add(email.NextAttemptAt!.Value - Now);
        }

        Assert.Equal(
            [30, 60, 120, 240, 300, 300], // 5 min de teto
            delays.Select(d => (int)d.TotalSeconds));
    }

    [Fact]
    public async Task TransientError_OnTheLastAttempt_MarksFailed()
    {
        var email = SeedPending(maxAttempts: 2);
        _sender.Next = Failure(EmailSendStatus.TransientError);

        Assert.Equal(ProcessEmailOutcome.RetryScheduled, await Handler().HandleAsync(email.Id));
        Assert.Equal(ProcessEmailOutcome.Failed, await Handler().HandleAsync(email.Id));

        Assert.Equal(EmailStatus.Failed, email.Status);
        Assert.Equal(2, email.Attempts);
        Assert.Null(email.NextAttemptAt);
        Assert.Single(_store.Outbox); // só o primeiro retry
    }

    [Fact]
    public async Task PermanentError_MarksFailedWithoutRetry()
    {
        var email = SeedPending();
        _sender.Next = Failure(EmailSendStatus.PermanentError);

        Assert.Equal(ProcessEmailOutcome.Failed, await Handler().HandleAsync(email.Id));

        Assert.Equal(EmailStatus.Failed, email.Status);
        Assert.Equal(1, email.Attempts);
        Assert.Equal(AttemptOutcome.PermanentError, Assert.Single(_store.Attempts).Outcome);
        Assert.Empty(_store.Outbox);
    }

    [Fact]
    public async Task AmbiguousResult_IsRetriedByDefault_AndRecordedAsUnknown()
    {
        var email = SeedPending();
        _sender.Next = Failure(EmailSendStatus.Ambiguous);

        Assert.Equal(ProcessEmailOutcome.RetryScheduled, await Handler().HandleAsync(email.Id));

        Assert.Equal(AttemptOutcome.Unknown, Assert.Single(_store.Attempts).Outcome);
        Assert.Single(_store.Outbox);
    }

    [Fact]
    public async Task AmbiguousResult_CanBeConfiguredToFail()
    {
        _retry = new RetryOptions { AmbiguousResult = AmbiguousResultHandling.Fail };
        var email = SeedPending();
        _sender.Next = Failure(EmailSendStatus.Ambiguous);

        Assert.Equal(ProcessEmailOutcome.Failed, await Handler().HandleAsync(email.Id));
        Assert.Empty(_store.Outbox);
    }

    [Fact]
    public async Task SenderException_IsTreatedAsAmbiguous()
    {
        var email = SeedPending();
        _sender.Throw = new InvalidOperationException("conexão caiu");

        Assert.Equal(ProcessEmailOutcome.RetryScheduled, await Handler().HandleAsync(email.Id));

        Assert.Contains("conexão caiu", email.LastError);
        Assert.Equal(AttemptOutcome.Unknown, Assert.Single(_store.Attempts).Outcome);
    }

    // ---------- circuito aberto ----------

    [Fact]
    public async Task ProviderUnavailable_PostponesWithoutSendingOrConsumingAttempts()
    {
        var email = SeedPending();
        _availability.RetryAfter = TimeSpan.FromSeconds(30);

        var outcome = await Handler().HandleAsync(email.Id);

        Assert.Equal(ProcessEmailOutcome.Postponed, outcome);
        Assert.Empty(_sender.Received);
        Assert.Equal(EmailStatus.Pending, email.Status);
        Assert.Equal(0, email.Attempts);
        Assert.Empty(_store.Attempts);

        // Espera do circuito + até 50% de espalhamento (jitter fixo em 1.0 nos testes).
        var postponed = Assert.Single(_store.Outbox);
        Assert.Equal(Now.AddSeconds(45), postponed.AvailableAt);
        Assert.Equal(postponed.AvailableAt, email.NextAttemptAt);
    }

    [Fact]
    public async Task Postpone_LosingTheRaceToAnotherWorker_IsSkipped()
    {
        var email = SeedPending();
        _availability.RetryAfter = TimeSpan.FromSeconds(30);
        _store.ThrowOnNextSave = new ConcurrencyConflictException("outro worker", new Exception());

        Assert.Equal(ProcessEmailOutcome.Skipped, await Handler().HandleAsync(email.Id));
        Assert.Empty(_store.Outbox);
    }

    // ---------- idempotência e concorrência ----------

    [Fact]
    public async Task UnknownEmail_ReturnsNotFound()
    {
        var outcome = await Handler().HandleAsync(Guid.NewGuid());

        Assert.Equal(ProcessEmailOutcome.NotFound, outcome);
        Assert.Empty(_sender.Received);
    }

    [Fact]
    public async Task AlreadySentEmail_IsSkippedWithoutSendingAgain()
    {
        var email = SeedPending();
        await Handler().HandleAsync(email.Id);

        var outcome = await Handler().HandleAsync(email.Id);

        Assert.Equal(ProcessEmailOutcome.Skipped, outcome);
        Assert.Single(_sender.Received);
        Assert.Single(_store.Attempts);
    }

    [Fact]
    public async Task CancelledEmail_IsSkipped()
    {
        var email = SeedPending();
        email.Cancel(Now);

        Assert.Equal(ProcessEmailOutcome.Skipped, await Handler().HandleAsync(email.Id));
        Assert.Empty(_sender.Received);
    }

    [Fact]
    public async Task ConcurrentWorkerWinsTheTransition_IsSkippedWithoutSending()
    {
        var email = SeedPending();
        _store.ThrowOnNextSave = new ConcurrencyConflictException("outro worker", new Exception());

        var outcome = await Handler().HandleAsync(email.Id);

        Assert.Equal(ProcessEmailOutcome.Skipped, outcome);
        Assert.Empty(_sender.Received);
    }

    [Fact]
    public async Task LeaseLostDuringTheSend_IsSkipped_InsteadOfFailingTheMessage()
    {
        // O envio demorou mais que o lease; a recuperação já reagendou o e-mail
        // e mudou o RowVersion. A segunda gravação falha: nada a fazer além de ACK.
        var email = SeedPending();
        _sender.OnSend = () =>
            _store.ThrowOnNextSave = new ConcurrencyConflictException("recuperado", new Exception());

        Assert.Equal(ProcessEmailOutcome.Skipped, await Handler().HandleAsync(email.Id));
    }

    private sealed class ScriptedSender : IEmailSender
    {
        public EmailSendResult Next { get; set; } = EmailSendResult.Success("prov-default");
        public Exception? Throw { get; set; }
        public Action? OnSend { get; set; }
        public List<EmailMessage> Received { get; } = [];

        public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
        {
            OnSend?.Invoke();
            Received.Add(message);
            if (Throw is not null) throw Throw;
            return Task.FromResult(Next);
        }
    }

    private sealed class ScriptedAvailability : IEmailSenderAvailability
    {
        public TimeSpan? RetryAfter { get; set; }
    }
}
