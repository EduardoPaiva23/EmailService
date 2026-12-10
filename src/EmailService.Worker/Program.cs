using EmailService.Application;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.ProcessEmail;
using EmailService.Infrastructure;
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

// Registrados antes de AddApplication, que só usa o padrão se nada foi configurado.
builder.Services.AddSingleton(
    builder.Configuration.GetSection(OutboxDispatcherOptions.SectionName).Get<OutboxDispatcherOptions>()
    ?? new OutboxDispatcherOptions());
builder.Services.AddSingleton(
    builder.Configuration.GetSection(EmailProcessingOptions.SectionName).Get<EmailProcessingOptions>()
    ?? new EmailProcessingOptions());

builder.Services
    .AddApplication()
    .AddInfrastructure(builder.Configuration);

builder.Services.AddHostedService<OutboxDispatcherService>();
builder.Services.AddHostedService<EmailConsumerService>();
// Jobs de recuperação e limpeza (Etapa 7) entram aqui.

// Tempo para os envios em andamento terminarem no desligamento (padrão do .NET: 30 s).
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));

var host = builder.Build();
host.Run();
