using EmailService.Application;
using EmailService.Application.Messaging;
using EmailService.Infrastructure;
using EmailService.Worker.HostedServices;

var builder = Host.CreateApplicationBuilder(args);

// Registrado antes de AddApplication, que só usa o padrão se nada foi configurado.
builder.Services.AddSingleton(
    builder.Configuration.GetSection(OutboxDispatcherOptions.SectionName).Get<OutboxDispatcherOptions>()
    ?? new OutboxDispatcherOptions());

builder.Services
    .AddApplication()
    .AddInfrastructure(builder.Configuration);

builder.Services.AddHostedService<OutboxDispatcherService>();
// Consumidor RabbitMQ (Etapa 5) e jobs de recuperação e limpeza (Etapa 7) entram aqui.

var host = builder.Build();
host.Run();
