using EmailService.Application.Abstractions.EmailSending;
using EmailService.Application.Diagnostics;
using EmailService.Application.Messaging;
using EmailService.Application.Security;
using EmailService.Application.UseCases.DataRetention;
using EmailService.Application.UseCases.GetEmailStatus;
using EmailService.Application.UseCases.ListEmails;
using EmailService.Application.UseCases.ManageEmail;
using EmailService.Application.UseCases.ProcessEmail;
using EmailService.Application.UseCases.RecoverAbandonedEmails;
using EmailService.Application.UseCases.ReprocessDeadLetters;
using EmailService.Application.UseCases.SendEmail;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EmailService.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        // Relógio injetável: os testes podem substituí-lo por um FakeTimeProvider.
        services.TryAddSingleton(TimeProvider.System);

        // Métricas: IMeterFactory (AddMetrics é idempotente; os hosts já o registram).
        services.AddMetrics();
        services.TryAddSingleton<EmailMetrics>();

        services.TryAddSingleton(new SendEmailOptions());
        services.AddScoped<SendEmailHandler>();
        services.AddScoped<GetEmailStatusHandler>();
        services.AddScoped<ListEmailsHandler>();
        services.AddScoped<CancelEmailHandler>();
        services.AddScoped<RetryEmailHandler>();
        services.AddScoped<ApiKeyAuthenticator>();
        services.AddValidatorsFromAssemblyContaining<SendEmailCommandValidator>(ServiceLifetime.Singleton);

        services.TryAddSingleton(new OutboxDispatcherOptions());
        services.AddScoped<OutboxDispatcher>();

        services.TryAddSingleton(new EmailProcessingOptions());
        services.TryAddSingleton(new RetryOptions());
        services.TryAddSingleton(sp => new RetryBackoff(sp.GetRequiredService<RetryOptions>()));
        // Padrão sem circuit breaker; a Infrastructure registra o real junto com o sender.
        services.TryAddSingleton<IEmailSenderAvailability, AlwaysAvailable>();
        services.AddScoped<ProcessEmailHandler>();

        services.TryAddSingleton(new RecoveryOptions());
        services.AddScoped<RecoverAbandonedEmailsHandler>();

        services.TryAddSingleton(new DataRetentionOptions());
        services.AddScoped<DataRetentionHandler>();

        services.AddScoped<ReprocessDeadLettersHandler>();

        return services;
    }
}
