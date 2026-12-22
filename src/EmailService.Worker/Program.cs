using EmailService.Application;
using EmailService.Application.Diagnostics;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.DataRetention;
using EmailService.Application.UseCases.ProcessEmail;
using EmailService.Application.UseCases.RecoverAbandonedEmails;
using EmailService.Infrastructure;
using EmailService.Infrastructure.Health;
using EmailService.ServiceDefaults;
using EmailService.Worker.Commands;
using EmailService.Worker.HostedServices;

// WebApplication, e não só Host: o Worker não tem API, mas precisa de um
// servidor HTTP mínimo para /health/live e /health/ready (Etapa 9).
var builder = WebApplication.CreateBuilder(args);

// Logs (Serilog), traces e métricas (OpenTelemetry) e o check de liveness.
builder.AddServiceDefaults(
    serviceName: "EmailService.Worker",
    activitySources: [EmailServiceDiagnostics.SourceName],
    meters: [EmailMetrics.MeterName]);

// Readiness do Worker: banco e broker (Unhealthy se caírem) e SMTP (Degraded).
builder.Services.AddHealthChecks()
    .AddSqlServerCheck(ServiceDefaultsExtensions.ReadyTag)
    .AddWorkerDependencyChecks(builder.Configuration, ServiceDefaultsExtensions.ReadyTag);

// Registradas antes de AddApplication, que só usa o padrão se nada foi configurado.
AddOptions<OutboxDispatcherOptions>(OutboxDispatcherOptions.SectionName);
AddOptions<EmailProcessingOptions>(EmailProcessingOptions.SectionName);
AddOptions<RetryOptions>(RetryOptions.SectionName);
AddOptions<RecoveryOptions>(RecoveryOptions.SectionName);
AddOptions<DataRetentionOptions>(DataRetentionOptions.SectionName);
AddOptions<BacklogMetricsOptions>(BacklogMetricsOptions.SectionName);

builder.Services
    .AddApplication()
    .AddInfrastructure(builder.Configuration);

// Modo comando (ex.: reprocess-dlq): roda uma tarefa e sai, sem os serviços contínuos.
var isCommand = ReprocessDeadLettersCommand.IsRequested(args);
if (!isCommand)
{
    builder.Services.AddHostedService<OutboxDispatcherService>();
    builder.Services.AddHostedService<EmailConsumerService>();
    builder.Services.AddHostedService<AbandonedEmailRecoveryService>();
    builder.Services.AddHostedService<DataRetentionService>();
    builder.Services.AddHostedService<BacklogMetricsService>();
}

// Tempo para os envios em andamento terminarem no desligamento (padrão do .NET: 30 s).
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));

var app = builder.Build();

if (isCommand)
{
    // O comando não sobe o servidor HTTP: usa só os serviços.
    // DisposeAsync: a conexão RabbitMQ (singleton) só tem descarte assíncrono.
    try { return await ReprocessDeadLettersCommand.RunAsync(app); }
    finally { await app.DisposeAsync(); }
}

app.MapDefaultEndpoints();
await app.RunAsync(); // descarta o host ao terminar
return 0;

void AddOptions<T>(string sectionName) where T : class, new() =>
    builder.Services.AddSingleton(builder.Configuration.GetSection(sectionName).Get<T>() ?? new T());
