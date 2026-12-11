using MailKit.Security;

namespace EmailService.Infrastructure.EmailSending;

/// <summary>Seção <c>EmailSending</c>: qual implementação de IEmailSender usar.</summary>
public static class EmailSendingProviders
{
    public const string SectionName = "EmailSending";
    public const string Smtp = "Smtp";
    public const string Fake = "Fake";
}

/// <summary>
/// Seção de configuração <c>Smtp</c>. Usuário e senha vêm de User Secrets
/// (desenvolvimento) ou variáveis de ambiente (<c>Smtp__UserName</c>, <c>Smtp__Password</c>).
/// </summary>
public sealed class SmtpOptions
{
    public const string SectionName = "Smtp";

    public string Host { get; init; } = "localhost";
    public int Port { get; init; } = 587;

    /// <summary>
    /// TLS. Padrão seguro: <c>StartTls</c> (exige criptografia). O Mailpit local
    /// não tem TLS, por isso o ambiente de desenvolvimento usa <c>None</c>.
    /// </summary>
    public SecureSocketOptions Security { get; init; } = SecureSocketOptions.StartTls;

    /// <summary>Sem usuário, não autentica (ex.: Mailpit).</summary>
    public string? UserName { get; init; }
    public string? Password { get; init; }

    public string FromAddress { get; init; } = "nao-responda@emailservice.local";
    public string? FromName { get; init; } = "Email Service";

    /// <summary>Tempo máximo de cada leitura ou escrita na rede.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Conexões simultâneas com o servidor. Alinhar com RabbitMq:ConsumerConcurrency.</summary>
    public int MaxConnections { get; init; } = 4;

    /// <summary>Reaproveitar a conexão entre envios (desligue se o provedor não permitir).</summary>
    public bool ReuseConnections { get; init; } = true;

    /// <summary>Conexão ociosa por mais tempo que isto é fechada e reaberta (servidores derrubam conexões paradas).</summary>
    public TimeSpan ConnectionIdleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Depois deste número de envios a conexão é renovada (muitos provedores impõem limite).</summary>
    public int MaxMessagesPerConnection { get; init; } = 100;
}
