using System.Net;
using System.Text.Json;
using EmailService.IntegrationTests.EmailSending;
using EmailService.IntegrationTests.Messaging;
using EmailService.IntegrationTests.Persistence;
using EmailService.Worker.HostedServices;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace EmailService.IntegrationTests.Observability;

/// <summary>
/// Sobe o Worker real em memória (hosted services incluídos) e consulta os
/// endpoints de saúde. O tipo genérico só localiza o assembly do Worker.
/// </summary>
internal sealed class WorkerFactory(IDictionary<string, string?> settings) : WebApplicationFactory<BacklogMetricsService>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        foreach (var (key, value) in settings)
            builder.UseSetting(key, value);
    }
}

[Collection(SqlServerCollection.Name)]
public sealed class WorkerHealthTests(SqlServerFixture sql, RabbitMqFixture rabbit, MailpitFixture mailpit)
    : IClassFixture<RabbitMqFixture>, IClassFixture<MailpitFixture>
{
    private Dictionary<string, string?> Settings(int? smtpPort = null) => new(rabbit.Settings)
    {
        ["ConnectionStrings:EmailServiceDb"] = sql.ConnectionString,
        ["EmailSending:Provider"] = "Smtp",
        ["Smtp:Host"] = mailpit.Host,
        ["Smtp:Port"] = (smtpPort ?? mailpit.Port).ToString(),
        ["Smtp:Security"] = "None"
    };

    private static async Task<JsonElement> ChecksAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("checks");

    [Fact]
    public async Task Ready_ChecksDatabaseBrokerAndSmtp()
    {
        await using var worker = new WorkerFactory(Settings());

        var response = await worker.CreateClient().GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var checks = await ChecksAsync(response);
        foreach (var name in new[] { "sqlserver", "rabbitmq", "smtp" })
            Assert.Equal("Healthy", checks.GetProperty(name).GetProperty("status").GetString());
    }

    [Fact]
    public async Task SmtpDown_IsDegraded_AndReadyStays200()
    {
        // Sem SMTP o Worker ainda trabalha (adia e reagenda): não deve sair de serviço.
        await using var worker = new WorkerFactory(Settings(smtpPort: 1));

        var response = await worker.CreateClient().GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Degraded", body.GetProperty("status").GetString());
        Assert.Equal("Degraded", body.GetProperty("checks").GetProperty("smtp").GetProperty("status").GetString());
    }
}
