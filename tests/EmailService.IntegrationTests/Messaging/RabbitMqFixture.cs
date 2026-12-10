using System.Net;
using System.Net.Sockets;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace EmailService.IntegrationTests.Messaging;

/// <summary>
/// RabbitMQ descartável. A porta do host é fixa (escolhida livre na criação)
/// para que o broker volte no mesmo endereço depois de StopAsync/StartAsync,
/// como um broker real que reinicia.
/// </summary>
public sealed class RabbitMqFixture : IAsyncLifetime
{
    public const string UserName = "test";
    public const string Password = "test-password";

    public int Port { get; } = GetFreeTcpPort();

    private readonly RabbitMqContainer _container;

    public RabbitMqFixture()
    {
        _container = new RabbitMqBuilder("rabbitmq:4-management")
            .WithUsername(UserName)
            .WithPassword(Password)
            .WithPortBinding(Port, RabbitMqBuilder.RabbitMqPort)
            .Build();
    }

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public Task StopBrokerAsync() => _container.StopAsync();

    public Task StartBrokerAsync() => _container.StartAsync();

    /// <summary>Configuração da seção RabbitMq apontando para este container.</summary>
    public IDictionary<string, string?> Settings => new Dictionary<string, string?>
    {
        ["RabbitMq:HostName"] = "localhost",
        ["RabbitMq:Port"] = Port.ToString(),
        ["RabbitMq:UserName"] = UserName,
        ["RabbitMq:Password"] = Password
    };

    /// <summary>Conexão própria do teste, para inspecionar filas.</summary>
    public Task<IConnection> ConnectAsync() => new ConnectionFactory
    {
        HostName = "localhost",
        Port = Port,
        UserName = UserName,
        Password = Password
    }.CreateConnectionAsync();

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
