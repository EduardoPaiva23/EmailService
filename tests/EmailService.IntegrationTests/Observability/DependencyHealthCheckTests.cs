using System.Text;
using EmailService.Application.Abstractions.EmailSending;
using EmailService.Infrastructure.EmailSending;
using EmailService.Infrastructure.Health;
using EmailService.Infrastructure.Messaging;
using EmailService.IntegrationTests.EmailSending;
using EmailService.IntegrationTests.Messaging;
using MailKit.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using RabbitMQ.Client;

namespace EmailService.IntegrationTests.Observability;

public sealed class RabbitMqHealthAndDepthTests(RabbitMqFixture rabbit) : IClassFixture<RabbitMqFixture>
{
    private static HealthCheckContext Context(HealthStatus failureStatus) => new()
    {
        Registration = new HealthCheckRegistration("teste", _ => null!, failureStatus, tags: null)
    };

    private RabbitMqOptions Options(int? port = null) => new()
    {
        HostName = "localhost",
        Port = port ?? rabbit.Port,
        UserName = RabbitMqFixture.UserName,
        Password = RabbitMqFixture.Password,
        ConnectionTimeout = TimeSpan.FromSeconds(2)
    };

    [Fact]
    public async Task RabbitMq_Reachable_IsHealthy()
    {
        await using var connections = new RabbitMqConnectionProvider(Options());

        var result = await new RabbitMqHealthCheck(connections).CheckHealthAsync(Context(HealthStatus.Unhealthy));

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task RabbitMq_Unreachable_UsesTheRegisteredFailureStatus()
    {
        await using var connections = new RabbitMqConnectionProvider(Options(port: 1));

        var result = await new RabbitMqHealthCheck(connections).CheckHealthAsync(Context(HealthStatus.Unhealthy));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.NotNull(result.Exception);
    }

    [Fact]
    public async Task QueueInspector_ReportsReadyMessagesPerQueue()
    {
        await using var connections = new RabbitMqConnectionProvider(Options());
        await using (var connection = await rabbit.ConnectAsync())
        await using (var channel = await connection.CreateChannelAsync())
        {
            await RabbitMqTopology.DeclareAsync(channel, deliveryLimit: 5, CancellationToken.None);
            await channel.QueuePurgeAsync(RabbitMqTopology.SendQueue);
            await channel.QueuePurgeAsync(RabbitMqTopology.DeadLetterQueue);
            for (var i = 0; i < 3; i++)
                await channel.BasicPublishAsync("", RabbitMqTopology.SendQueue, Encoding.UTF8.GetBytes("{}"));
            await channel.BasicPublishAsync("", RabbitMqTopology.DeadLetterQueue, Encoding.UTF8.GetBytes("{}"));
        }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        QueueDepths depths;
        do
        {
            depths = await new RabbitMqQueueInspector(connections).GetDepthsAsync(CancellationToken.None);
        } while (depths != new QueueDepths(3, 1) && DateTime.UtcNow < deadline && await Delay());

        Assert.Equal(new QueueDepths(3, 1), depths);
    }

    private static async Task<bool> Delay()
    {
        await Task.Delay(100);
        return true;
    }
}

public sealed class SmtpHealthCheckTests(MailpitFixture mailpit) : IClassFixture<MailpitFixture>
{
    private static readonly HealthCheckContext Context = new()
    {
        Registration = new HealthCheckRegistration("smtp", _ => null!, HealthStatus.Degraded, tags: null)
    };

    private SmtpOptions Options(int? port = null) => new()
    {
        Host = mailpit.Host,
        Port = port ?? mailpit.Port,
        Security = SecureSocketOptions.None,
        Timeout = TimeSpan.FromSeconds(3)
    };

    private sealed class Availability(TimeSpan? retryAfter) : IEmailSenderAvailability
    {
        public TimeSpan? RetryAfter { get; } = retryAfter;
    }

    [Fact]
    public async Task ServerResponding_IsHealthy()
    {
        var result = await new SmtpHealthCheck(Options(), new Availability(null)).CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Healthy, result.Status);
    }

    [Fact]
    public async Task ServerDown_IsDegraded_NotUnhealthy()
    {
        var result = await new SmtpHealthCheck(Options(port: 1), new Availability(null)).CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.NotNull(result.Exception);
    }

    [Fact]
    public async Task CircuitOpen_IsDegraded_WithoutTouchingTheNetwork()
    {
        // Porta 1: se o check tentasse conectar, falharia com exceção.
        var result = await new SmtpHealthCheck(Options(port: 1), new Availability(TimeSpan.FromSeconds(20)))
            .CheckHealthAsync(Context);

        Assert.Equal(HealthStatus.Degraded, result.Status);
        Assert.Null(result.Exception);
        Assert.Contains("Circuito aberto", result.Description);
    }
}
