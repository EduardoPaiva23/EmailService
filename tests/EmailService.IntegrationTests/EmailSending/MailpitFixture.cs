using System.Net.Http.Json;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace EmailService.IntegrationTests.EmailSending;

/// <summary>
/// Mailpit descartável: servidor SMTP (1025) que guarda tudo o que recebe e
/// uma API HTTP (8025) para o teste conferir o que chegou. Com o modo chaos
/// ligado, o servidor pode responder erros SMTP escolhidos pelo teste.
/// </summary>
public sealed class MailpitFixture : IAsyncLifetime
{
    private const int SmtpPort = 1025;
    private const int HttpPort = 8025;

    private readonly IContainer _container = new ContainerBuilder()
        .WithImage("axllent/mailpit:v1.34.0")
        .WithPortBinding(SmtpPort, assignRandomHostPort: true)
        .WithPortBinding(HttpPort, assignRandomHostPort: true)
        .WithEnvironment("MP_ENABLE_CHAOS", "true")
        .WithWaitStrategy(Wait.ForUnixContainer()
            .UntilHttpRequestIsSucceeded(r => r.ForPort(HttpPort).ForPath("/api/v1/info")))
        .Build();

    private HttpClient _http = null!;

    public string Host => _container.Hostname;
    public int Port => _container.GetMappedPublicPort(SmtpPort);

    public async Task InitializeAsync()
    {
        await _container.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri($"http://{Host}:{_container.GetMappedPublicPort(HttpPort)}") };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _container.DisposeAsync();
    }

    /// <summary>Faz o servidor recusar a fase indicada (Sender = MAIL FROM, Recipient = RCPT TO) com o código dado.</summary>
    public async Task SetChaosAsync(string trigger, int errorCode)
    {
        var response = await _http.PutAsJsonAsync("/api/v1/chaos",
            new Dictionary<string, object> { [trigger] = new { ErrorCode = errorCode, Probability = 100 } });
        response.EnsureSuccessStatusCode();
    }

    public async Task ResetChaosAsync() =>
        (await _http.PutAsJsonAsync("/api/v1/chaos", new { })).EnsureSuccessStatusCode();

    /// <summary>Busca a mensagem recebida pelo assunto (o teste usa um assunto único).</summary>
    public async Task<JsonElement?> FindBySubjectAsync(string subject)
    {
        for (var i = 0; i < 20; i++)
        {
            var search = await _http.GetFromJsonAsync<JsonElement>(
                $"/api/v1/search?query={Uri.EscapeDataString($"subject:\"{subject}\"")}");
            var messages = search.GetProperty("messages");
            if (messages.GetArrayLength() > 0)
            {
                var id = messages[0].GetProperty("ID").GetString();
                return await _http.GetFromJsonAsync<JsonElement>($"/api/v1/message/{id}");
            }
            await Task.Delay(100);
        }
        return null;
    }

    public async Task<int> CountBySubjectAsync(string subject)
    {
        var search = await _http.GetFromJsonAsync<JsonElement>(
            $"/api/v1/search?query={Uri.EscapeDataString($"subject:\"{subject}\"")}");
        return search.GetProperty("messages").GetArrayLength();
    }
}
