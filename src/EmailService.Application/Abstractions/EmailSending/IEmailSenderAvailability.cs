namespace EmailService.Application.Abstractions.EmailSending;

/// <summary>
/// Diz se vale a pena tentar enviar agora. Com o provedor fora (circuito
/// aberto), o e-mail é adiado sem consumir tentativa.
/// </summary>
public interface IEmailSenderAvailability
{
    /// <summary>Null: disponível. Senão, quanto esperar antes de tentar.</summary>
    TimeSpan? RetryAfter { get; }
}

/// <summary>Sem circuit breaker (ex.: sender simulado): sempre disponível.</summary>
public sealed class AlwaysAvailable : IEmailSenderAvailability
{
    public TimeSpan? RetryAfter => null;
}
