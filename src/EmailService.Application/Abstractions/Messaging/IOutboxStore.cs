using EmailService.Domain.Entities;

namespace EmailService.Application.Abstractions.Messaging;

public sealed record OutboxBacklog(int Pending, DateTime? OldestAvailableAt);

/// <summary>
/// Operações do Outbox Dispatcher sobre a tabela OutboxMessages. Cada método
/// é atômico e gravado imediatamente; não participa da IUnitOfWork.
/// </summary>
public interface IOutboxStore
{
    /// <summary>
    /// Reivindica até <paramref name="batchSize"/> eventos pendentes
    /// (<c>PublishedAt IS NULL</c>, <c>AvailableAt &lt;= now</c>) sem lease válido,
    /// gravando <c>LockedBy</c>/<c>LockedUntil</c> em um único UPDATE.
    /// </summary>
    Task<IReadOnlyList<OutboxMessage>> ClaimBatchAsync(
        string lockedBy, int batchSize, DateTime now, DateTime lockedUntil, CancellationToken cancellationToken);

    /// <summary>
    /// Marca como publicado, se o lease ainda for de <paramref name="lockedBy"/>.
    /// </summary>
    /// <returns>False se o lease foi perdido (outra instância assumiu o evento).</returns>
    Task<bool> MarkPublishedAsync(Guid id, string lockedBy, DateTime publishedAt, CancellationToken cancellationToken);

    /// <summary>
    /// Registra a falha (<c>PublishAttempts + 1</c>, <c>LastError</c>) e libera o
    /// lease, para que o evento seja tentado de novo na próxima varredura.
    /// </summary>
    Task MarkFailedAsync(Guid id, string lockedBy, string error, CancellationToken cancellationToken);

    /// <summary>
    /// Eventos disponíveis (<c>AvailableAt &lt;= now</c>) e não publicados: quantos são e
    /// o <c>AvailableAt</c> mais antigo. Eventos agendados para o futuro (retries)
    /// não contam: estão esperando de propósito.
    /// </summary>
    Task<OutboxBacklog> GetBacklogAsync(DateTime now, CancellationToken cancellationToken);
}
