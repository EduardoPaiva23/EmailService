using EmailService.Application.Abstractions.EmailSending;
using EmailService.Infrastructure.EmailSending;
using EmailService.Infrastructure.Messaging;
using MailKit.Net.Smtp;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EmailService.Infrastructure.Health;

/// <summary>
/// RabbitMQ pronto = a conexão do processo está aberta (ou pode ser aberta
/// agora). Usa a mesma conexão do publicador e do consumidor: o check mede o
/// que o serviço realmente usa, sem abrir conexões extras a cada consulta.
/// </summary>
public sealed class RabbitMqHealthCheck(RabbitMqConnectionProvider connections) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var connection = await connections.GetConnectionAsync(cancellationToken);
            return connection.IsOpen
                ? HealthCheckResult.Healthy("Conexão com o broker aberta.")
                : new HealthCheckResult(context.Registration.FailureStatus, "Conexão com o broker fechada.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Broker inacessível.", ex);
        }
    }
}

/// <summary>
/// SMTP: primeiro consulta o circuit breaker (sem rede); com o circuito
/// fechado, abre uma conexão, recebe a saudação 220 e encerra com QUIT. Não
/// autentica nem envia nada.
/// <para>
/// Falha aqui é <b>Degraded</b>, não Unhealthy: o Worker continua funcionando
/// (adia e reagenda envios), e reiniciá-lo ou tirá-lo de serviço não ajudaria.
/// </para>
/// </summary>
public sealed class SmtpHealthCheck(SmtpOptions options, IEmailSenderAvailability availability) : IHealthCheck
{
    private static readonly TimeSpan MaxProbeTimeout = TimeSpan.FromSeconds(5);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (availability.RetryAfter is { } wait)
        {
            return new HealthCheckResult(context.Registration.FailureStatus,
                $"Circuito aberto: envios adiados por mais {wait.TotalSeconds:F0} s.");
        }

        using var client = new SmtpClient
        {
            Timeout = (int)Math.Min(options.Timeout.TotalMilliseconds, MaxProbeTimeout.TotalMilliseconds)
        };
        try
        {
            await client.ConnectAsync(options.Host, options.Port, options.Security, cancellationToken);
            await client.DisconnectAsync(quit: true, cancellationToken);
            return HealthCheckResult.Healthy("Servidor SMTP respondendo.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Servidor SMTP inacessível.", ex);
        }
    }
}
