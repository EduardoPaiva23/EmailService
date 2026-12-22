using EmailService.Infrastructure.EmailSending;
using EmailService.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EmailService.Infrastructure.Health;

public static class HealthChecksRegistration
{
    public const string SqlServer = "sqlserver";
    public const string RabbitMq = "rabbitmq";
    public const string Smtp = "smtp";

    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// SQL Server: <c>CanConnectAsync</c> do EF Core (abre conexão e executa
    /// um comando trivial). Toda instância precisa do banco.
    /// </summary>
    public static IHealthChecksBuilder AddSqlServerCheck(this IHealthChecksBuilder builder, params string[] tags) =>
        builder.AddDbContextCheck<AppDbContext>(SqlServer, HealthStatus.Unhealthy, tags);

    /// <summary>
    /// Dependências só do Worker: RabbitMQ (Unhealthy se cair: sem broker o
    /// Worker não recebe nada) e SMTP (Degraded: o Worker adia e reagenda).
    /// O SMTP só é verificado com o provedor real (<c>EmailSending:Provider = Smtp</c>).
    /// </summary>
    public static IHealthChecksBuilder AddWorkerDependencyChecks(
        this IHealthChecksBuilder builder, IConfiguration configuration, params string[] tags)
    {
        builder.AddCheck<RabbitMqHealthCheck>(RabbitMq, HealthStatus.Unhealthy, tags, CheckTimeout);

        var provider = configuration[$"{EmailSendingProviders.SectionName}:Provider"] ?? EmailSendingProviders.Smtp;
        if (provider.Equals(EmailSendingProviders.Smtp, StringComparison.OrdinalIgnoreCase))
            builder.AddCheck<SmtpHealthCheck>(Smtp, HealthStatus.Degraded, tags, CheckTimeout);

        return builder;
    }
}
