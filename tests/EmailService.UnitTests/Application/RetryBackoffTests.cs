using EmailService.Application.UseCases.ProcessEmail;

namespace EmailService.UnitTests.Application;

public class RetryBackoffTests
{
    private static readonly RetryOptions Options = new()
    {
        BaseDelay = TimeSpan.FromSeconds(30),
        MaxDelay = TimeSpan.FromMinutes(30)
    };

    [Theory]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(3, 120)]
    [InlineData(4, 240)]
    [InlineData(7, 1800)] // 32 min, limitado a 30
    [InlineData(40, 1800)] // sem overflow em expoentes grandes
    public void Delay_GrowsExponentially_UpToTheMaximum(int failedAttempt, int expectedSeconds)
    {
        var backoff = new RetryBackoff(Options, random: () => 1.0);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), backoff.DelayAfter(failedAttempt));
    }

    [Theory]
    [InlineData(0.0, 60)] // metade
    [InlineData(0.5, 90)]
    [InlineData(1.0, 120)] // valor cheio
    public void Jitter_PicksBetweenHalfAndTheFullDelay(double random, int expectedSeconds)
    {
        var backoff = new RetryBackoff(Options, random: () => random);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), backoff.DelayAfter(3));
    }

    [Theory]
    [InlineData(0.0, 30)]
    [InlineData(1.0, 45)]
    public void Spread_NeverAnticipatesTheWait(double random, int expectedSeconds)
    {
        var backoff = new RetryBackoff(Options, random: () => random);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), backoff.Spread(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void RealRandom_SpreadsDelaysApart()
    {
        // Sem jitter, mil e-mails que falharam juntos voltariam no mesmo instante.
        var backoff = new RetryBackoff(Options);

        var delays = Enumerable.Range(0, 1000).Select(_ => backoff.DelayAfter(3)).ToList();

        Assert.All(delays, d => Assert.InRange(d, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120)));
        Assert.True(delays.Distinct().Count() > 100);
    }
}
