using System.Diagnostics;
using System.Text.Json;
using EmailService.Application.Abstractions.Messaging;
using EmailService.Application.Diagnostics;
using EmailService.Domain.Entities;
using Microsoft.Extensions.Logging;

namespace EmailService.Application.Messaging;

public sealed class OutboxDispatcherOptions
{
    public const string SectionName = "OutboxDispatcher";

    /// <summary>Eventos reivindicados por varredura.</summary>
    public int BatchSize { get; init; } = 100;

    /// <summary>Intervalo entre varreduras quando não há eventos pendentes.</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Validade do lease. Deve ser bem maior que o tempo para publicar um lote:
    /// se vencer no meio, outra instância pode publicar o mesmo evento de novo.
    /// </summary>
    public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Identifica esta instância em OutboxMessages.LockedBy.</summary>
    public string InstanceId { get; init; } =
        $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}";

    /// <summary>
    /// Espera máxima entre varreduras quando todo o lote falha (ex.: broker fora).
    /// A espera dobra a cada varredura sem sucesso, a partir de PollInterval.
    /// </summary>
    public TimeSpan MaxFailureBackoff { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>Resultado de uma varredura: eventos reivindicados e quantos deles foram publicados.</summary>
public readonly record struct OutboxDispatchResult(int Claimed, int Published)
{
    /// <summary>Havia eventos e nenhum foi publicado: provável indisponibilidade do broker.</summary>
    public bool AllFailed => Claimed > 0 && Published == 0;
}

/// <summary>
/// Publica no broker os eventos pendentes da Outbox. Entrega at-least-once:
/// um evento pode ser publicado mais de uma vez (ex.: a instância cai entre
/// o ack do broker e a marcação PublishedAt), por isso o consumidor precisa
/// ser idempotente.
/// </summary>
public sealed class OutboxDispatcher(
    IOutboxStore store,
    IMessagePublisher publisher,
    TimeProvider timeProvider,
    OutboxDispatcherOptions options,
    ILogger<OutboxDispatcher> logger)
{
    /// <summary>Executa uma varredura.</summary>
    /// <summary>
    /// Espera antes da próxima varredura. Lote cheio: nenhuma (há mais na fila).
    /// Varreduras seguidas sem sucesso: dobra a partir de PollInterval, até
    /// MaxFailureBackoff. Caso normal: PollInterval.
    /// </summary>
    public static TimeSpan DelayBeforeNextScan(
        OutboxDispatchResult lastScan, int consecutiveFailedScans, OutboxDispatcherOptions options)
    {
        if (consecutiveFailedScans > 0)
        {
            var exponent = Math.Min(consecutiveFailedScans, 20);
            var backoffMs = options.PollInterval.TotalMilliseconds * Math.Pow(2, exponent);
            return TimeSpan.FromMilliseconds(Math.Min(backoffMs, options.MaxFailureBackoff.TotalMilliseconds));
        }

        return lastScan.Published >= options.BatchSize ? TimeSpan.Zero : options.PollInterval;
    }

    public async Task<OutboxDispatchResult> DispatchBatchAsync(CancellationToken cancellationToken = default)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var batch = await store.ClaimBatchAsync(
            options.InstanceId, options.BatchSize, now, now + options.LeaseDuration, cancellationToken);

        var published = 0;
        foreach (var message in batch)
        {
            if (await TryPublishAsync(message, cancellationToken))
                published++;
        }
        return new OutboxDispatchResult(batch.Count, published);
    }

    private async Task<bool> TryPublishAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        // Span "publish", filho do contexto gravado com o evento (a requisição
        // da API ou o processamento que agendou o retry), e não da varredura
        // do Dispatcher: assim o trace de cada e-mail fica contínuo.
        using var activity = EmailServiceDiagnostics.ActivitySource.StartActivity(
            $"publish {message.Type}",
            ActivityKind.Producer,
            EmailServiceDiagnostics.ParseTraceParent(message.TraceParent));
        activity?.SetTag(EmailServiceDiagnostics.Tags.MessagingSystem, "rabbitmq");
        activity?.SetTag(EmailServiceDiagnostics.Tags.MessagingOperation, "send");
        activity?.SetTag(EmailServiceDiagnostics.Tags.MessagingMessageId, message.Id);

        try
        {
            // O consumidor continua a partir deste span. Sem coleta de traces
            // (activity nula), repassa o contexto original para não perdê-lo.
            await publisher.PublishAsync(
                new OutgoingMessage(message.Id, message.Type, message.Payload, ReadCorrelationId(message.Payload),
                    activity?.Id ?? message.TraceParent),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            // Segue para o próximo: o evento volta a ficar disponível na próxima varredura.
            logger.LogWarning(ex, "Falha ao publicar o evento {OutboxMessageId} ({Type}).", message.Id, message.Type);
            await store.MarkFailedAsync(message.Id, options.InstanceId, ex.Message, cancellationToken);
            return false;
        }

        var marked = await store.MarkPublishedAsync(
            message.Id, options.InstanceId, timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
        if (!marked)
        {
            // O lease venceu e outra instância reivindicou o evento: ele pode ser publicado de novo.
            logger.LogWarning(
                "Evento {OutboxMessageId} publicado, mas o lease foi perdido antes de marcá-lo.", message.Id);
        }
        return true;
    }

    /// <summary>Lê "correlationId" do payload JSON, se existir.</summary>
    private static Guid? ReadCorrelationId(string payload)
    {
        try
        {
            using var json = JsonDocument.Parse(payload);
            return json.RootElement.ValueKind == JsonValueKind.Object
                   && json.RootElement.TryGetProperty("correlationId", out var value)
                   && value.TryGetGuid(out var id)
                ? id
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
