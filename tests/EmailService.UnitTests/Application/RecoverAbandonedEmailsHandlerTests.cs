using EmailService.Application.Exceptions;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.ProcessEmail;
using EmailService.Application.UseCases.RecoverAbandonedEmails;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EmailService.UnitTests.Application;

public class RecoverAbandonedEmailsHandlerTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime T0 = Start.UtcDateTime;

    private readonly InMemoryStore _store = new();
    private readonly FakeTimeProvider _clock = new(Start);
    private readonly TestMetrics _metrics = new();

    private RecoverAbandonedEmailsHandler Handler() => new(
        _store, _store, _store,
        new RetryBackoff(new RetryOptions { BaseDelay = TimeSpan.FromSeconds(30) }, random: () => 1.0),
        _clock, _metrics.Metrics, NullLogger<RecoverAbandonedEmailsHandler>.Instance);

    /// <summary>Simula um Worker que assumiu o e-mail em T0 (lease de 2 min) e morreu.</summary>
    private (Email Email, EmailAttempt Attempt) SeedAbandoned(int maxAttempts = 5, DateTime? startedAt = null)
    {
        var t = startedAt ?? T0;
        var email = Email.Create(Guid.NewGuid(), Guid.NewGuid(), "a@example.com", "Assunto", "Corpo", false,
            maxAttempts, t);
        email.StartProcessing(t, t.AddMinutes(2));
        var attempt = EmailAttempt.Start(email.Id, 1, t, "worker-morto");
        _store.Emails.Add(email);
        _store.Attempts.Add(attempt);
        return (email, attempt);
    }

    [Fact]
    public async Task FindsOnlyProcessingEmailsWhoseLeaseExpired()
    {
        var (expired, _) = SeedAbandoned();
        _clock.Advance(TimeSpan.FromMinutes(3));
        var (stillLeased, _) = SeedAbandoned(startedAt: _clock.GetUtcNow().UtcDateTime); // assumido agora: lease até daqui a 2 min

        var ids = await Handler().FindAbandonedAsync(batchSize: 10);

        Assert.Equal([expired.Id], ids);
        Assert.DoesNotContain(stillLeased.Id, ids);
    }

    [Fact]
    public async Task AbandonedEmail_ReturnsToPending_WithUnknownAttempt_AndRetryEvent()
    {
        var (email, attempt) = SeedAbandoned();
        _clock.Advance(TimeSpan.FromMinutes(3));
        var now = _clock.GetUtcNow().UtcDateTime;

        Assert.True(await Handler().RecoverAsync(email.Id));

        // A tentativa fica como Unknown: o Worker pode ter enviado antes de morrer.
        Assert.Equal(AttemptOutcome.Unknown, attempt.Outcome);
        Assert.Equal(now, attempt.FinishedAt);
        Assert.Contains("abandonado", attempt.ErrorMessage);

        Assert.Equal(EmailStatus.Pending, email.Status);
        Assert.Equal(1, email.Attempts);
        Assert.Null(email.LockedUntil);
        Assert.Equal(now.AddSeconds(30), email.NextAttemptAt);

        var retry = Assert.Single(_store.Outbox);
        Assert.Equal(SendEmailMessage.Type, retry.Type);
        Assert.Equal(email.NextAttemptAt, retry.AvailableAt);
    }

    [Fact]
    public async Task AbandonedOnTheLastAttempt_MarksFailed()
    {
        var (email, _) = SeedAbandoned(maxAttempts: 1);
        _clock.Advance(TimeSpan.FromMinutes(3));

        Assert.True(await Handler().RecoverAsync(email.Id));

        Assert.Equal(EmailStatus.Failed, email.Status);
        Assert.Empty(_store.Outbox);
    }

    [Fact]
    public async Task EmailThatFinishedMeanwhile_IsLeftAlone()
    {
        // Encontrado como abandonado, mas o Worker terminou antes da recuperação chegar nele.
        var (email, attempt) = SeedAbandoned();
        _clock.Advance(TimeSpan.FromMinutes(3));
        attempt.Finish(_clock.GetUtcNow().UtcDateTime, AttemptOutcome.Success);
        email.MarkSent(_clock.GetUtcNow().UtcDateTime, "prov-1");

        Assert.False(await Handler().RecoverAsync(email.Id));
        Assert.Equal(EmailStatus.Sent, email.Status);
        Assert.Empty(_store.Outbox);
    }

    [Fact]
    public async Task LeaseNotExpiredYet_IsLeftAlone()
    {
        var (email, attempt) = SeedAbandoned();
        _clock.Advance(TimeSpan.FromMinutes(1));

        Assert.False(await Handler().RecoverAsync(email.Id));
        Assert.Equal(EmailStatus.Processing, email.Status);
        Assert.Null(attempt.FinishedAt);
    }

    [Fact]
    public async Task ConcurrentRecovery_LosesTheRaceGracefully()
    {
        var (email, _) = SeedAbandoned();
        _clock.Advance(TimeSpan.FromMinutes(3));
        _store.ThrowOnNextSave = new ConcurrencyConflictException("outra instância", new Exception());

        Assert.False(await Handler().RecoverAsync(email.Id));
        Assert.Empty(_store.Outbox);
    }

    [Fact]
    public async Task UnknownEmail_IsIgnored()
    {
        Assert.False(await Handler().RecoverAsync(Guid.NewGuid()));
    }
}
