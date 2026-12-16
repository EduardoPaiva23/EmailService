using EmailService.Application;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.DataRetention;
using EmailService.Application.UseCases.ProcessEmail;
using EmailService.Application.UseCases.RecoverAbandonedEmails;
using EmailService.Infrastructure;
using EmailService.Worker.Commands;
using EmailService.Worker.HostedServices;
using Serilog;

var builder = Host.CreateApplicationBuilder(args);

// Mesmo formato de log da API. CorrelationId e EmailId vêm do escopo aberto
// pelo consumidor para cada mensagem (Enrich.FromLogContext).
builder.Services.AddSerilog((services, logger) => logger
    .ReadFrom.Configuration(builder.Configuration)
    .ReadFrom.Services(services)
    .Enrich.FromLogContext()
    .WriteTo.Console(outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] {CorrelationId} {Message:lj}{NewLine}{Exception}"));

// Registradas antes de AddApplication, que só usa o padrão se nada foi configurado.
AddOptions<OutboxDispatcherOptions>(OutboxDispatcherOptions.SectionName);
AddOptions<EmailProcessingOptions>(EmailProcessingOptions.SectionName);
AddOptions<RetryOptions>(RetryOptions.SectionName);
AddOptions<RecoveryOptions>(RecoveryOptions.SectionName);
AddOptions<DataRetentionOptions>(DataRetentionOptions.SectionName);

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
}

// Tempo para os envios em andamento terminarem no desligamento (padrão do .NET: 30 s).
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));

var host = builder.Build();

if (isCommand)
{
    // DisposeAsync: a conexão RabbitMQ (singleton) só tem descarte assíncrono.
    try { return await ReprocessDeadLettersCommand.RunAsync(host); }
    finally { await ((IAsyncDisposable)host).DisposeAsync(); }
}

await host.RunAsync(); // descarta o host ao terminar
return 0;

void AddOptions<T>(string sectionName) where T : class, new() =>
    builder.Services.AddSingleton(builder.Configuration.GetSection(sectionName).Get<T>() ?? new T());
