namespace EmailService.Application.Abstractions.Messaging;

/// <summary>Mensagem lida da DLQ, ainda sem confirmação (continua lá até uma das ações).</summary>
/// <param name="Reason">Motivo da morte informado pelo broker (ex.: rejected, delivery_limit).</param>
public sealed record DeadLetter(ulong DeliveryTag, string? MessageId, string? Type, string Body, string? Reason);

/// <summary>
/// Sessão de leitura da Dead Letter Queue. Cada mensagem recebida deve ter
/// exatamente uma ação; até lá, ela não sai da DLQ (se o processo cair, o
/// broker a devolve). As ações publicam antes de confirmar: na pior hipótese
/// a mensagem fica duplicada, nunca perdida.
/// </summary>
public interface IDeadLetterQueue : IAsyncDisposable
{
    /// <summary>Quantas mensagens estão na DLQ agora.</summary>
    Task<uint> CountAsync(CancellationToken cancellationToken);

    /// <summary>Próxima mensagem, ou null se a DLQ estiver vazia.</summary>
    Task<DeadLetter?> ReceiveAsync(CancellationToken cancellationToken);

    /// <summary>Publica de novo na fila principal e remove da DLQ.</summary>
    Task RequeueAsync(DeadLetter message, CancellationToken cancellationToken);

    /// <summary>Remove da DLQ sem publicar.</summary>
    Task DiscardAsync(DeadLetter message, CancellationToken cancellationToken);

    /// <summary>Mantém na DLQ, movendo para o fim, para a leitura seguir adiante.</summary>
    Task KeepAsync(DeadLetter message, CancellationToken cancellationToken);
}
