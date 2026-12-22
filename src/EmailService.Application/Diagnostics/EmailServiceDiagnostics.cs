using System.Diagnostics;

namespace EmailService.Application.Diagnostics;

/// <summary>
/// Fonte dos traces do serviço. Usa só <see cref="ActivitySource"/>, da
/// biblioteca padrão do .NET: Application e Infrastructure não dependem do
/// OpenTelemetry. Quem coleta e exporta (o SDK do OpenTelemetry) é
/// configurado apenas nos hosts, com <c>AddSource(SourceName)</c>.
/// <para>
/// Sem ouvinte registrado, <c>StartActivity</c> devolve null e o custo é
/// quase zero; por isso todo uso é com <c>?.</c>.
/// </para>
/// </summary>
public static class EmailServiceDiagnostics
{
    public const string SourceName = "EmailService";

    public static readonly ActivitySource ActivitySource = new(SourceName);

    /// <summary>
    /// Contexto do trace atual no formato W3C <c>traceparent</c>
    /// (<c>00-{trace-id}-{span-id}-{flags}</c>), para atravessar fronteiras
    /// assíncronas (Outbox, fila). Null se não houver trace em andamento.
    /// </summary>
    public static string? CurrentTraceParent() =>
        Activity.Current is { IdFormat: ActivityIdFormat.W3C } activity ? activity.Id : null;

    /// <summary>Lê um <c>traceparent</c>; contexto vazio (default) se ausente ou inválido.</summary>
    public static ActivityContext ParseTraceParent(string? traceParent) =>
        traceParent is not null && ActivityContext.TryParse(traceParent, traceState: null, isRemote: true, out var context)
            ? context
            : default;

    // Nomes de atributos das convenções semânticas do OpenTelemetry para mensageria.
    public static class Tags
    {
        public const string MessagingSystem = "messaging.system";
        public const string MessagingDestination = "messaging.destination.name";
        public const string MessagingOperation = "messaging.operation.type";
        public const string MessagingMessageId = "messaging.message.id";
        public const string EmailId = "emailservice.email.id";
        public const string Outcome = "emailservice.outcome";
    }
}
