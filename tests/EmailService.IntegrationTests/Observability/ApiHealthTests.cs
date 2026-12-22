using System.Net;
using System.Text.Json;
using EmailService.IntegrationTests.Api;
using EmailService.IntegrationTests.Persistence;

namespace EmailService.IntegrationTests.Observability;

[Collection(SqlServerCollection.Name)]
public sealed class ApiHealthTests(SqlServerFixture fixture)
{
    // Porta 1 fechada: a conexão falha na hora, sem esperar timeout de rede.
    private const string UnreachableDb =
        "Server=127.0.0.1,1;Database=x;User Id=sa;Password=nao-usada;TrustServerCertificate=True;Connect Timeout=2";

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Fact]
    public async Task Live_IsHealthy_WithoutApiKey()
    {
        await using var factory = new EmailApiFactory(fixture.ConnectionString);

        var response = await factory.CreateClient().GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await ReadAsync(response);
        Assert.Equal("Healthy", body.GetProperty("status").GetString());
        Assert.True(body.GetProperty("checks").TryGetProperty("self", out _));
        Assert.False(body.GetProperty("checks").TryGetProperty("sqlserver", out _)); // liveness não olha dependências
    }

    [Fact]
    public async Task Ready_ChecksOnlySqlServer()
    {
        await using var factory = new EmailApiFactory(fixture.ConnectionString);

        var response = await factory.CreateClient().GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var checks = (await ReadAsync(response)).GetProperty("checks");
        Assert.Equal("Healthy", checks.GetProperty("sqlserver").GetProperty("status").GetString());
        // A API não depende do RabbitMQ para aceitar e-mails (Outbox).
        Assert.False(checks.TryGetProperty("rabbitmq", out _));
    }

    [Fact]
    public async Task Ready_DatabaseDown_Returns503_ButLiveStays200()
    {
        await using var factory = new EmailApiFactory(UnreachableDb);
        var client = factory.CreateClient();

        var ready = await client.GetAsync("/health/ready");
        var live = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ready.StatusCode);
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        // O endpoint é anônimo: nada de endereço ou credencial na resposta.
        // (O check do EF Core usa CanConnectAsync, que devolve false em vez de
        // lançar exceção; por isso aqui não há nem o tipo do erro.)
        var text = await ready.Content.ReadAsStringAsync();
        var sqlserver = JsonDocument.Parse(text).RootElement.GetProperty("checks").GetProperty("sqlserver");
        Assert.Equal("Unhealthy", sqlserver.GetProperty("status").GetString());
        Assert.DoesNotContain("127.0.0.1", text);
        Assert.DoesNotContain("nao-usada", text);
    }
}
