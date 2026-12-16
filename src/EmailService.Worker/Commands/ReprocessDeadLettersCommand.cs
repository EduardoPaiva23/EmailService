using EmailService.Application.UseCases.ReprocessDeadLetters;

namespace EmailService.Worker.Commands;

/// <summary>
/// Comando administrativo, executado sob demanda e não como serviço:
/// <code>
/// dotnet run --project src/EmailService.Worker -- reprocess-dlq --max 100
/// </code>
/// Roda uma vez, imprime o resumo e termina. Usa a mesma configuração do
/// Worker (banco e RabbitMQ), mas não inicia os hosted services.
/// </summary>
internal static class ReprocessDeadLettersCommand
{
    public const string Name = "reprocess-dlq";
    private const int DefaultMax = 100;

    public static bool IsRequested(string[] args) =>
        args.Length > 0 && args[0].Equals(Name, StringComparison.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(IHost host)
    {
        var configuration = host.Services.GetRequiredService<IConfiguration>();
        var logger = host.Services.GetRequiredService<ILogger<ReprocessDeadLettersHandler>>();

        // "--max 50" chega pela configuração de linha de comando como a chave "max".
        var max = configuration.GetValue("max", DefaultMax);
        if (max < 1)
        {
            logger.LogError("--max deve ser pelo menos 1 (recebido: {Max})", max);
            return 2;
        }

        // Ctrl+C interrompe com segurança: o que não foi confirmado volta para a DLQ.
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };

        try
        {
            await using var scope = host.Services.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetRequiredService<ReprocessDeadLettersHandler>();
            var result = await handler.HandleAsync(max, cancellation.Token);

            logger.LogInformation(
                "DLQ reprocessada: {Total} avaliada(s), {Requeued} devolvida(s) à fila, {Discarded} descartada(s), {Kept} mantida(s)",
                result.Total, result.Requeued, result.Discarded, result.Kept);
            return 0;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Reprocessamento interrompido; mensagens sem ação continuam na DLQ");
            return 130;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Falha ao reprocessar a DLQ");
            return 1;
        }
    }
}
