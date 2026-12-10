using RabbitMQ.Client;

namespace EmailService.Infrastructure.Messaging;

/// <summary>
/// Mantém uma única conexão TCP com o broker por processo (conexões são
/// caras; canais são leves). Se a conexão cair, a recuperação automática da
/// biblioteca tenta restabelecê-la. Se ela não estiver aberta quando pedida
/// (ex.: o broker estava fora no início), uma nova é criada.
/// </summary>
public sealed class RabbitMqConnectionProvider(RabbitMqOptions options) : IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IConnection? _connection;

    public async Task<IConnection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        if (_connection is { IsOpen: true })
            return _connection;

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (_connection is { IsOpen: true })
                return _connection;

            if (_connection is not null)
            {
                await _connection.DisposeAsync();
                _connection = null;
            }

            var factory = new ConnectionFactory
            {
                HostName = options.HostName,
                Port = options.Port,
                VirtualHost = options.VirtualHost,
                UserName = options.UserName,
                Password = options.Password,
                ClientProvidedName = options.ClientName,
                RequestedConnectionTimeout = options.ConnectionTimeout,
                AutomaticRecoveryEnabled = true,
                TopologyRecoveryEnabled = true
            };
            _connection = await factory.CreateConnectionAsync(cancellationToken);
            return _connection;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_connection is not null)
            await _connection.DisposeAsync();
        _lock.Dispose();
    }
}
