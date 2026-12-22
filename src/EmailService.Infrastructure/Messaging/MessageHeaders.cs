using System.Text;

namespace EmailService.Infrastructure.Messaging;

/// <summary>Cabeçalhos AMQP próprios do serviço.</summary>
public static class MessageHeaders
{
    /// <summary>
    /// Contexto W3C, com o mesmo nome do cabeçalho HTTP. Ferramentas que
    /// entendem W3C Trace Context reconhecem o nome sem configuração.
    /// </summary>
    public const string TraceParent = "traceparent";

    /// <summary>
    /// Instante da publicação em milissegundos Unix. A propriedade padrão
    /// <c>timestamp</c> do AMQP tem resolução de segundos, grossa demais para
    /// medir a espera na fila.
    /// </summary>
    public const string PublishedAtMs = "x-emailservice-published-at-ms";

    /// <summary>
    /// Lê um cabeçalho de texto. O cliente .NET entrega strings AMQP como
    /// <c>byte[]</c> (UTF-8), não como <c>string</c>.
    /// </summary>
    public static string? ReadString(IDictionary<string, object?>? headers, string name) =>
        headers?.TryGetValue(name, out var value) == true
            ? value switch
            {
                byte[] bytes => Encoding.UTF8.GetString(bytes),
                string text => text,
                _ => value?.ToString()
            }
            : null;

    public static long? ReadLong(IDictionary<string, object?>? headers, string name) =>
        headers?.TryGetValue(name, out var value) == true
            ? value switch
            {
                long l => l,
                int i => i,
                _ => long.TryParse(ReadString(headers, name), out var parsed) ? parsed : null
            }
            : null;
}
