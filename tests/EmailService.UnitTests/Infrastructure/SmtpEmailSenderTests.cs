using EmailService.Infrastructure.EmailSending;

namespace EmailService.UnitTests.Infrastructure;

public class SmtpEmailSenderTests
{
    [Theory]
    [InlineData("2.0.0 Ok: queued as 4F7kXq2bN8z3", "4F7kXq2bN8z3")]
    [InlineData("OK queued as ABC123", "ABC123")]
    [InlineData("Ok: QUEUED AS id-1", "id-1")]
    public void ProviderMessageId_ComesFromTheQueueIdInTheResponse(string response, string expected)
    {
        Assert.Equal(expected, SmtpEmailSender.ExtractProviderMessageId(response, "fallback@local"));
    }

    [Theory]
    [InlineData("2.0.0 Ok")]
    [InlineData("")]
    [InlineData(null)]
    public void ProviderMessageId_FallsBackToMessageId_WhenTheServerGivesNoQueueId(string? response)
    {
        Assert.Equal("fallback@local", SmtpEmailSender.ExtractProviderMessageId(response, "fallback@local"));
    }

    [Fact]
    public void ProviderMessageId_IsLimitedTo256Characters()
    {
        var id = SmtpEmailSender.ExtractProviderMessageId("queued as " + new string('x', 400), "f");

        Assert.Equal(256, id.Length);
    }
}
