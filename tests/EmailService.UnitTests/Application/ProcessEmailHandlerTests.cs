using EmailService.Application.Abstractions.EmailSending;
using EmailService.Application.Exceptions;
using EmailService.Application.UseCases.ProcessEmail;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EmailService.UnitTests.Application;

public class ProcessEmailHandlerTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly EmailProcessingOptions Options = new()
    {
        LockDuration = TimeSpan.FromMinutes(2),
        WorkerId = "worker-1"
    };

    private readonly InMemoryStore _store = new();
    private readonly FakeTimeProvider _clock = new(Start);
    private readonly ScriptedSender _sender = new();

    private ProcessEmailHandler Handler() =>
        new(_store, _store, _sender, _clock, Options, NullLogger<ProcessEmailHandler>.Instance);

    private Email SeedPending()
    {
        var email = Email.Create(Guid.NewGuid(), Guid.NewGuid(), "a@example.com", "Assunto", "<p>Oi</p>", true, 5,
            Start.UtcDateTime);
        _store.Emails.Add(email);
        return email;
    }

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
            Assert.Equal(Start.UtcDateTime.AddMinutes(2), email.LockedUntil);
            // A tentativa já foi gravada antes de chamar o provedor.
            Assert.Equal(1, _store.SaveCount);
            Assert.Single(_store.Attempts);
        };

        await Handler().HandleAsync(email.Id);
    }

    [Theory]
    [InlineData(EmailSendStatus.TransientError, AttemptOutcome.TransientError)]
    [InlineData(EmailSendStatus.PermanentError, AttemptOutcome.PermanentError)]
    [InlineData(EmailSendStatus.Ambiguous, AttemptOutcome.Unknown)]
    public async Task AnyFailure_MarksFailedForNow(EmailSendStatus status, AttemptOutcome expectedOutcome)
    {
        var email = SeedPending();
        _sender.Next = new EmailSendResult(status, ProviderMessageId: null, SmtpStatusCode: 451, Error: "falhou");

        var outcome = await Handler().HandleAsync(email.Id);

        Assert.Equal(ProcessEmailOutcome.Failed, outcome);
        Assert.Equal(EmailStatus.Failed, email.Status);
        Assert.Equal("falhou", email.LastError);
        var attempt = Assert.Single(_store.Attempts);
        Assert.Equal(expectedOutcome, attempt.Outcome);
        Assert.Equal(451, attempt.SmtpStatusCode);
    }

    [Fact]
    public async Task SenderException_MarksFailedWithUnknownOutcome()
    {
        var email = SeedPending();
        _sender.Throw = new InvalidOperationException("conexão caiu");

        var outcome = await Handler().HandleAsync(email.Id);

        Assert.Equal(ProcessEmailOutcome.Failed, outcome);
        Assert.Equal(EmailStatus.Failed, email.Status);
        Assert.Contains("conexão caiu", email.LastError);
        Assert.Equal(AttemptOutcome.Unknown, Assert.Single(_store.Attempts).Outcome);
    }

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
        email.Cancel(Start.UtcDateTime);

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
}
