namespace EmailService.Application.Abstractions.Persistence;

/// <summary>
/// Remoção de dados antigos direto no banco, em lotes de no máximo
/// <c>batchSize</c> linhas. Cada chamada é uma transação curta.
/// </summary>
public interface IDataRetentionStore
{
    /// <summary>Eventos da Outbox já publicados antes de <paramref name="publishedBefore"/>.</summary>
    Task<int> DeletePublishedOutboxMessagesAsync(DateTime publishedBefore, int batchSize, CancellationToken cancellationToken);

    /// <summary>Chaves de idempotência com ExpiresAt já vencido.</summary>
    Task<int> DeleteExpiredIdempotencyKeysAsync(DateTime now, int batchSize, CancellationToken cancellationToken);

    /// <summary>
    /// E-mails em estado final (Sent, Failed, Cancelled) criados antes de
    /// <paramref name="createdBefore"/>. Tentativas e chaves vão junto (cascata).
    /// </summary>
    Task<int> DeleteFinishedEmailsAsync(DateTime createdBefore, int batchSize, CancellationToken cancellationToken);
}
