using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EmailService.ServiceDefaults;

/// <summary>
/// Resposta JSON dos health checks, com o estado de cada dependência:
/// <code>
/// { "status": "Degraded", "durationMs": 42.1,
///   "checks": { "sqlserver": { "status": "Healthy", ... },
///               "smtp": { "status": "Degraded", "description": "Circuito aberto...", "error": "SocketException" } } }
/// </code>
/// O endpoint é anônimo: da exceção sai só o tipo, nunca a mensagem, que
/// pode conter nomes de servidores, portas ou trechos de connection string.
/// </summary>
internal static class HealthResponseWriter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static Task WriteAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";

        var body = new
        {
            status = report.Status.ToString(),
            durationMs = Math.Round(report.TotalDuration.TotalMilliseconds, 1),
            checks = report.Entries.ToDictionary(
                entry => entry.Key,
                entry => new
                {
                    status = entry.Value.Status.ToString(),
                    description = entry.Value.Description,
                    durationMs = Math.Round(entry.Value.Duration.TotalMilliseconds, 1),
                    error = entry.Value.Exception?.GetType().Name
                })
        };

        return context.Response.WriteAsync(JsonSerializer.Serialize(body, Json));
    }
}
