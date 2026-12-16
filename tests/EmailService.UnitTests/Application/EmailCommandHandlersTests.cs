using EmailService.Application.Exceptions;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.ManageEmail;
using EmailService.Application.UseCases.SendEmail;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;
using EmailService.Domain.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace EmailService.UnitTests.Application;

public class EmailCommandHandlersTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Owner = Guid.NewGuid();

    private readonly InMemoryStore _store = new();
    private readonly FakeTimeProvider _clock = new(Start);

    private CancelEmailHandler CancelHandler() =>
        new(_store, _store, _clock, NullLogger<CancelEmailHandler>.Instance);

    private RetryEmailHandler RetryHandler() =>
        new(_store, _store, _store, _clock, new SendEmailOptions { MaxAttempts = 3 },
            NullLogger<RetryEmailHandler>.Instance);

    private Email Seed(EmailStatus status)
    {
        var t = Start.UtcDateTime;
        var email = Email.Create(Owner, Guid.NewGuid(), "a@example.com", "Assunto", "Corpo", false, 2, t);
        if (status is EmailStatus.Processing or EmailStatus.Sent or EmailStatus.Failed)
            email.StartProcessing(t, t.AddMinutes(1));
        if (status == EmailStatus.Sent) email.MarkSent(t, "id");
        if (status == EmailStatus.Failed) email.MarkFailed(t, "550 mailbox unavailable");
        if (status == EmailStatus.Cancelled) email.Cancel(t);
        _store.Emails.Add(email);
        return email;
    }

    // ---------- Cancelamento ----------

    [Fact]
    public async Task Cancel_Pending_SavesCancelled()
    {
        var email = Seed(EmailStatus.Pending);
        _clock.Advance(TimeSpan.FromMinutes(1));

        var result = await CancelHandler().HandleAsync(new EmailCommand(Owner, email.Id));

        Assert.Equal(EmailStatus.Cancelled, result!.Status);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, result.UpdatedAt);
        Assert.Equal(1, _store.SaveCount);
    }

    [Theory]
    [InlineData(EmailStatus.Processing)]
    [InlineData(EmailStatus.Sent)]
    [InlineData(EmailStatus.Failed)]
    [InlineData(EmailStatus.Cancelled)]
    public async Task Cancel_NotPending_ThrowsTransitionAndSavesNothing(EmailStatus status)
    {
        var email = Seed(status);

        await Assert.ThrowsAsync<InvalidEmailStatusTransitionException>(
            () => CancelHandler().HandleAsync(new EmailCommand(Owner, email.Id)));
        Assert.Equal(0, _store.SaveCount);
    }

    [Fact]
    public async Task Cancel_EmailOfAnotherClient_IsNotFound_AndUntouched()
    {
        var email = Seed(EmailStatus.Pending);

        var result = await CancelHandler().HandleAsync(new EmailCommand(Guid.NewGuid(), email.Id));

        Assert.Null(result);
        Assert.Equal(EmailStatus.Pending, email.Status);
    }

    [Fact]
    public async Task Cancel_ConcurrentChange_PropagatesConflict()
    {
        var email = Seed(EmailStatus.Pending);
        _store.ThrowOnNextSave = new ConcurrencyConflictException("simulado", new Exception());

        await Assert.ThrowsAsync<ConcurrencyConflictException>(
            () => CancelHandler().HandleAsync(new EmailCommand(Owner, email.Id)));
    }

    // ---------- Retry manual ----------

    [Fact]
    public async Task Retry_Failed_ReturnsToPending_WithNewAttempts_AndOutboxEventNow()
    {
        var email = Seed(EmailStatus.Failed); // 1 tentativa usada
        _clock.Advance(TimeSpan.FromHours(1));
        var now = _clock.GetUtcNow().UtcDateTime;

        var result = await RetryHandler().HandleAsync(new EmailCommand(Owner, email.Id));

        Assert.Equal(EmailStatus.Pending, result!.Status);
        Assert.Equal(1, email.Attempts);
        Assert.Equal(4, email.MaxAttempts); // 1 + SendEmailOptions.MaxAttempts (3)

        var outbox = Assert.Single(_store.Outbox);
        Assert.Equal(SendEmailMessage.Type, outbox.Type);
        Assert.Equal(now, outbox.AvailableAt);
        Assert.Contains(email.Id.ToString(), outbox.Payload);
        Assert.Equal(1, _store.SaveCount); // e-mail e evento na mesma gravação
    }

    [Theory]
    [InlineData(EmailStatus.Pending)]
    [InlineData(EmailStatus.Processing)]
    [InlineData(EmailStatus.Sent)]
    [InlineData(EmailStatus.Cancelled)]
    public async Task Retry_NotFailed_ThrowsTransition_AndCreatesNoEvent(EmailStatus status)
    {
        var email = Seed(status);

        await Assert.ThrowsAsync<InvalidEmailStatusTransitionException>(
            () => RetryHandler().HandleAsync(new EmailCommand(Owner, email.Id)));
        Assert.Empty(_store.Outbox);
        Assert.Equal(0, _store.SaveCount);
    }

    [Fact]
    public async Task Retry_EmailOfAnotherClient_IsNotFound()
    {
        var email = Seed(EmailStatus.Failed);

        Assert.Null(await RetryHandler().HandleAsync(new EmailCommand(Guid.NewGuid(), email.Id)));
        Assert.Equal(EmailStatus.Failed, email.Status);
        Assert.Empty(_store.Outbox);
    }
}
