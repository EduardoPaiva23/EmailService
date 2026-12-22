using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;

namespace EmailService.ServiceDefaults;

public static class ServiceDefaultsExtensions
{
    /// <summary>Checks que dizem se o processo está vivo (sem dependências).</summary>
    public const string LiveTag = "live";

    /// <summary>Checks que dizem se o processo consegue trabalhar (com dependências).</summary>
    public const string ReadyTag = "ready";

    /// <summary>
    /// Endereço do coletor OTLP. Nome padrão do OpenTelemetry: funciona como
    /// variável de ambiente ou como chave no appsettings.
    /// </summary>
    public const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

    /// <summary>
    /// Logs (Serilog), traces e métricas (OpenTelemetry) e o check "self".
    /// <paramref name="activitySources"/> e <paramref name="meters"/> são as
    /// fontes próprias do serviço (ActivitySource e Meter) a coletar.
    /// </summary>
    public static TBuilder AddServiceDefaults<TBuilder>(
        this TBuilder builder, string serviceName, string[] activitySources, string[] meters)
        where TBuilder : IHostApplicationBuilder
    {
        AddSerilog(builder);
        AddOpenTelemetry(builder, serviceName, activitySources, meters);

        // Liveness: só confirma que o processo responde. Nunca inclua
        // dependências aqui: com o banco fora, o orquestrador reiniciaria
        // todas as instâncias em loop, e reiniciar não traz o banco de volta.
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), [LiveTag]);

        return builder;
    }

    /// <summary><c>/health/live</c> e <c>/health/ready</c>, com resposta em JSON.</summary>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(LiveTag),
            ResponseWriter = HealthResponseWriter.WriteAsync
        });

        // Readiness: Unhealthy em qualquer check vira 503; Degraded continua 200.
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(ReadyTag),
            ResponseWriter = HealthResponseWriter.WriteAsync
        });

        return app;
    }

    private static void AddSerilog(IHostApplicationBuilder builder)
    {
        // Remove os providers padrão (Console, Debug, EventLog) que o CreateBuilder
        // registra. Com writeToProviders: true o Serilog repassa para TODOS os
        // providers; sem esta linha cada log saía duas vezes no console (uma no
        // formato do Serilog e outra no "warn: ..." do console padrão). O provider
        // do OpenTelemetry é registrado depois, em AddOpenTelemetry, e fica.
        builder.Logging.ClearProviders();

        // Mesmo formato nos dois hosts. CorrelationId e EmailId vêm dos escopos
        // de log (middleware da API e consumidor do Worker).
        builder.Services.AddSerilog((services, logger) => logger
                .ReadFrom.Configuration(builder.Configuration)
                .ReadFrom.Services(services)
                .Enrich.FromLogContext()
                .WriteTo.Console(outputTemplate:
                    "[{Timestamp:HH:mm:ss} {Level:u3}] {CorrelationId} {Message:lj}{NewLine}{Exception}"),
            // Repassa os eventos também aos ILoggerProvider registrados, entre
            // eles o do OpenTelemetry: os logs chegam ao coletor com TraceId e
            // SpanId, e o painel mostra os logs de cada trace.
            writeToProviders: true);
    }

    private static void AddOpenTelemetry(
        IHostApplicationBuilder builder, string serviceName, string[] activitySources, string[] meters)
    {
        var otel = builder.Services.AddOpenTelemetry()
            // "Resource": quem está emitindo. É o que separa API e Worker no painel.
            .ConfigureResource(resource => resource.AddService(
                serviceName,
                serviceVersion: typeof(ServiceDefaultsExtensions).Assembly.GetName().Version?.ToString()))
            .WithTracing(tracing => tracing
                .AddSource(activitySources)
                // Requisições HTTP recebidas, exceto as sondas de saúde, que
                // chegam a cada poucos segundos e só poluiriam a lista de traces.
                .AddAspNetCoreInstrumentation(o => o.Filter = context =>
                    !context.Request.Path.StartsWithSegments("/health"))
                // Cada comando enviado ao SQL Server vira um span.
                .AddSqlClientInstrumentation())
            .WithMetrics(metrics => metrics
                .AddMeter(meters)
                .AddAspNetCoreInstrumentation()   // duração das requisições, conexões
                .AddSqlClientInstrumentation()    // duração dos comandos SQL
                .AddRuntimeInstrumentation())     // GC, threads, memória
            .WithLogging();

        // Sem endpoint configurado (ex.: testes), a telemetria é gerada mas
        // não exportada. Com ele, um único exportador OTLP envia os três sinais.
        if (!string.IsNullOrWhiteSpace(builder.Configuration[OtlpEndpointKey]))
            otel.UseOtlpExporter();
    }
}
