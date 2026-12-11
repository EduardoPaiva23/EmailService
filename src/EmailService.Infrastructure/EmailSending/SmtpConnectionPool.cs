using System.Collections.Concurrent;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Logging;

namespace EmailService.Infrastructure.EmailSending;

/// <summary>Uma conexão SMTP emprestada do pool. Usada por um envio de cada vez.</summary>
public sealed class PooledSmtpConnection(SmtpClient client)
{
    public SmtpClient Client { get; } = client;
    public int MessagesSent { get; set; }
    public DateTimeOffset LastUsedAt { get; set; }
}

/// <summary>
/// Mantém até <see cref="SmtpOptions.MaxConnections"/> conexões abertas e
/// autenticadas para reaproveitar entre envios. <see cref="SmtpClient"/> não
/// é thread-safe: cada conexão serve um envio por vez (empresta e devolve).
/// </summary>
public sealed class SmtpConnectionPool(
    SmtpOptions options,
    TimeProvider timeProvider,
    ILogger<SmtpConnectionPool> logger) : IAsyncDisposable
{
    private readonly SemaphoreSlim _slots = new(options.MaxConnections, options.MaxConnections);
    private readonly ConcurrentBag<PooledSmtpConnection> _idle = new();
    private int _opened;

    /// <summary>Conexões abertas desde o início (diagnóstico e testes).</summary>
    public int ConnectionsOpened => Volatile.Read(ref _opened);

    public async Task<PooledSmtpConnection> RentAsync(CancellationToken cancellationToken)
    {
        // Limita as conexões simultâneas: se todas estão em uso, espera uma ser devolvida.
        await _slots.WaitAsync(cancellationToken);
        try
        {
            while (_idle.TryTake(out var connection))
            {
                if (IsReusable(connection))
                    return connection;
                await CloseAsync(connection);
            }
            return await OpenAsync(cancellationToken);
        }
        catch
        {
            _slots.Release();
            throw;
        }
    }

    /// <summary>
    /// Devolve a conexão. <paramref name="healthy"/> = false (houve erro) descarta
    /// a conexão: o estado da sessão SMTP é desconhecido.
    /// </summary>
    public async Task ReturnAsync(PooledSmtpConnection connection, bool healthy)
    {
        try
        {
            connection.LastUsedAt = timeProvider.GetUtcNow();
            if (healthy && options.ReuseConnections && IsReusable(connection))
                _idle.Add(connection);
            else
                await CloseAsync(connection);
        }
        finally
        {
            _slots.Release();
        }
    }

    private bool IsReusable(PooledSmtpConnection connection) =>
        connection.Client.IsConnected
        && connection.MessagesSent < options.MaxMessagesPerConnection
        && timeProvider.GetUtcNow() - connection.LastUsedAt < options.ConnectionIdleTimeout;

    private async Task<PooledSmtpConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var client = new SmtpClient { Timeout = (int)options.Timeout.TotalMilliseconds };
        try
        {
            await client.ConnectAsync(options.Host, options.Port, options.Security, cancellationToken);
            if (!string.IsNullOrEmpty(options.UserName))
                await client.AuthenticateAsync(options.UserName, options.Password ?? "", cancellationToken);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        var count = Interlocked.Increment(ref _opened);
        logger.LogDebug("Conexão SMTP aberta com {Host}:{Port} (total aberto: {Count}).", options.Host, options.Port,
            count);
        return new PooledSmtpConnection(client) { LastUsedAt = timeProvider.GetUtcNow() };
    }

    private async Task CloseAsync(PooledSmtpConnection connection)
    {
        try
        {
            if (connection.Client.IsConnected)
            {
                // QUIT educado, mas sem esperar muito por um servidor que já pode ter caído.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await connection.Client.DisconnectAsync(quit: true, timeout.Token);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Falha ao encerrar conexão SMTP.");
        }
        finally
        {
            connection.Client.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        while (_idle.TryTake(out var connection))
            await CloseAsync(connection);
        _slots.Dispose();
    }
}
