using EmailService.Application.Abstractions.EmailSending;
using EmailService.Application.Abstractions.Messaging;
using EmailService.Application.Abstractions.Persistence;
using EmailService.Infrastructure.EmailSending;
using EmailService.Infrastructure.Messaging;
using EmailService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EmailService.Infrastructure;

public static class DependencyInjection
{
    public const string ConnectionStringName = "EmailServiceDb";

    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddDbContext<AppDbContext>(options =>
        {
            // Validado só quando o DbContext é usado, para que a composição
            // possa ser verificada sem banco configurado.
            var connectionString = configuration.GetConnectionString(ConnectionStringName);
            if (string.IsNullOrWhiteSpace(connectionString))
                throw new InvalidOperationException(
                    $"Connection string '{ConnectionStringName}' não configurada. " +
                    $"Defina ConnectionStrings:{ConnectionStringName} (User Secrets ou variável de ambiente).");

            options.UseSqlServer(connectionString);
        });

        services.AddScoped<IEmailRepository, EmailRepository>();
        services.AddScoped<IOutboxRepository, OutboxRepository>();
        services.AddScoped<IIdempotencyKeyRepository, IdempotencyKeyRepository>();
        services.AddScoped<IApiClientRepository, ApiClientRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        var seedSection = configuration.GetSection(DevelopmentSeedOptions.SectionName);
        services.AddSingleton(new DevelopmentSeedOptions(seedSection["ApiKey"], seedSection["ClientName"]));
        services.AddScoped<DevelopmentDataSeeder>();

        // Mensageria. Conexão e publicador são singletons: uma conexão TCP por processo.
        services.AddSingleton(
            configuration.GetSection(RabbitMqOptions.SectionName).Get<RabbitMqOptions>() ?? new RabbitMqOptions());
        services.AddSingleton<RabbitMqConnectionProvider>();
        services.AddSingleton<IMessagePublisher, RabbitMqMessagePublisher>();
        services.AddScoped<IOutboxStore, OutboxStore>();

        services.AddSingleton<RabbitMqEmailConsumer>();

        AddEmailSending(services, configuration);
        return services;
    }

    /// <summary>
    /// Escolhe o IEmailSender por <c>EmailSending:Provider</c>: <c>Smtp</c> (padrão)
    /// ou <c>Fake</c> (simulado, para demonstrações e testes).
    /// </summary>
    private static void AddEmailSending(IServiceCollection services, IConfiguration configuration)
    {
        var provider = configuration[$"{EmailSendingProviders.SectionName}:Provider"] ?? EmailSendingProviders.Smtp;

        if (provider.Equals(EmailSendingProviders.Smtp, StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton(
                configuration.GetSection(SmtpOptions.SectionName).Get<SmtpOptions>() ?? new SmtpOptions());
            services.AddSingleton<SmtpConnectionPool>();
            services.AddSingleton<IEmailSender, SmtpEmailSender>();
        }
        else if (provider.Equals(EmailSendingProviders.Fake, StringComparison.OrdinalIgnoreCase))
        {
            services.AddSingleton(
                configuration.GetSection(FakeEmailSenderOptions.SectionName).Get<FakeEmailSenderOptions>()
                ?? new FakeEmailSenderOptions());
            services.AddSingleton<IEmailSender, FakeEmailSender>();
        }
        else
        {
            throw new InvalidOperationException(
                $"{EmailSendingProviders.SectionName}:Provider '{provider}' inválido. Use " +
                $"'{EmailSendingProviders.Smtp}' ou '{EmailSendingProviders.Fake}'.");
        }
    }
}
