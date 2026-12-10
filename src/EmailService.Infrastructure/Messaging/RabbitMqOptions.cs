namespace EmailService.Infrastructure.Messaging;

/// <summary>Seção de configuração <c>RabbitMq</c>. A senha vem de User Secrets ou variável de ambiente.</summary>
public sealed class RabbitMqOptions
{
    public const string SectionName = "RabbitMq";

    public string HostName { get; init; } = "localhost";
    public int Port { get; init; } = 5672;
    public string VirtualHost { get; init; } = "/";
    public string UserName { get; init; } = "guest";
    public string Password { get; init; } = "guest";

    /// <summary>Nome da conexão no painel do RabbitMQ (ajuda a identificar quem está conectado).</summary>
    public string ClientName { get; init; } = "EmailService";

    /// <summary>Entregas máximas de uma mensagem na email.send antes de ir para a DLQ.</summary>
    public int DeliveryLimit { get; init; } = 5;

    /// <summary>Quanto esperar ao abrir a conexão antes de desistir.</summary>
    public TimeSpan ConnectionTimeout { get; init; } = TimeSpan.FromSeconds(10);
}
