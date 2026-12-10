using EmailService.Application.Abstractions.EmailSending;
using EmailService.Infrastructure.EmailSending;
using Microsoft.Extensions.Logging.Abstractions;

namespace EmailService.UnitTests.Infrastructure;

public class FakeEmailSenderTests
{
    private static readonly FakeEmailSender Sender =
        new(new FakeEmailSenderOptions { Delay = TimeSpan.Zero }, NullLogger<FakeEmailSender>.Instance);

    private static EmailMessage To(string recipient) => new(Guid.NewGuid(), recipient, "Assunto", "Corpo", false);

    [Fact]
    public async Task RegularRecipient_Succeeds_WithProviderMessageId()
    {
        var result = await Sender.SendAsync(To("cliente@example.com"), CancellationToken.None);

        Assert.Equal(EmailSendStatus.Success, result.Status);
        Assert.StartsWith("fake-", result.ProviderMessageId);
        Assert.Null(result.Error);
    }

    [Theory]
    [InlineData("fail-permanent@example.com", EmailSendStatus.PermanentError, 550)]
    [InlineData("FAIL-TRANSIENT+x@example.com", EmailSendStatus.TransientError, 451)]
    [InlineData("fail-ambiguous@example.com", EmailSendStatus.Ambiguous, null)]
    public async Task SpecialRecipients_SimulateFailures(string recipient, EmailSendStatus expected, int? smtpCode)
    {
        var result = await Sender.SendAsync(To(recipient), CancellationToken.None);

        Assert.Equal(expected, result.Status);
        Assert.Equal(smtpCode, result.SmtpStatusCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Null(result.ProviderMessageId);
    }

    [Fact]
    public async Task Delay_HonorsCancellation()
    {
        var slow = new FakeEmailSender(new FakeEmailSenderOptions { Delay = TimeSpan.FromMinutes(1) },
            NullLogger<FakeEmailSender>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow.SendAsync(To("a@example.com"), cts.Token));
    }
}
