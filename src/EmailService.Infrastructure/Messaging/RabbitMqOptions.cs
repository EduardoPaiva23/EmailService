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

    /// <summary>
    /// Prefetch (QoS): quantas mensagens o broker entrega ao consumidor sem ACK.
    /// É o "buffer" local; precisa ser maior ou igual a <see cref="ConsumerConcurrency"/>.
    /// </summary>
    public ushort PrefetchCount { get; init; } = 10;

    /// <summary>Quantas mensagens o consumidor processa ao mesmo tempo.</summary>
    public ushort ConsumerConcurrency { get; init; } = 4;

    /// <summary>
    /// Espera antes de devolver à fila uma mensagem que falhou por erro de
    /// infraestrutura. Com DeliveryLimit 5 e 5 s, a mensagem resiste a cerca
    /// de 25 s de banco fora antes de ir para a DLQ.
    /// </summary>
    public TimeSpan RequeueDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Quanto esperar ao abrir a conexão antes de desistir.</summary>
    public TimeSpan ConnectionTimeout { get; init; } = TimeSpan.FromSeconds(10);
}
