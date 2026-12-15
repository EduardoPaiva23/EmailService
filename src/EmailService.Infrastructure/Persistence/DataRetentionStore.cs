using EmailService.Application.Abstractions.Persistence;
using EmailService.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace EmailService.Infrastructure.Persistence;

/// <summary>
/// DELETE em lotes com <c>ExecuteDeleteAsync</c>: o comando vai direto ao
/// banco, sem carregar as entidades. <c>Take(n)</c> vira um <c>DELETE TOP (n)</c>,
/// que segura locks por pouco tempo e evita escalar para lock de tabela.
/// </summary>
internal sealed class DataRetentionStore(AppDbContext db) : IDataRetentionStore
{
    // Usa IX_OutboxMessages_PublishedAt (filtrado: PublishedAt IS NOT NULL).
    public Task<int> DeletePublishedOutboxMessagesAsync(DateTime publishedBefore, int batchSize,
        CancellationToken cancellationToken) =>
        db.OutboxMessages
            .Where(o => o.PublishedAt != null && o.PublishedAt < publishedBefore)
            .Take(batchSize)
            .ExecuteDeleteAsync(cancellationToken);

    // Usa IX_IdempotencyKeys_ExpiresAt.
    public Task<int> DeleteExpiredIdempotencyKeysAsync(DateTime now, int batchSize,
        CancellationToken cancellationToken) =>
        db.IdempotencyKeys
            .Where(k => k.ExpiresAt < now)
            .Take(batchSize)
            .ExecuteDeleteAsync(cancellationToken);

    // Usa IX_Emails_CreatedAt. EmailAttempts e IdempotencyKeys do e-mail saem
    // junto pelo ON DELETE CASCADE das chaves estrangeiras.
    public Task<int> DeleteFinishedEmailsAsync(DateTime createdBefore, int batchSize,
        CancellationToken cancellationToken) =>
        db.Emails
            .Where(e => e.CreatedAt < createdBefore
                        && (e.Status == EmailStatus.Sent
                            || e.Status == EmailStatus.Failed
                            || e.Status == EmailStatus.Cancelled))
            .Take(batchSize)
            .ExecuteDeleteAsync(cancellationToken);
}
