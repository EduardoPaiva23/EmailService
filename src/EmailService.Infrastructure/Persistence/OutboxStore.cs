using EmailService.Application.Abstractions.Messaging;
using EmailService.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace EmailService.Infrastructure.Persistence;

internal sealed class OutboxStore(AppDbContext db) : IOutboxStore
{
    public async Task<IReadOnlyList<OutboxMessage>> ClaimBatchAsync(
        string lockedBy, int batchSize, DateTime now, DateTime lockedUntil, CancellationToken cancellationToken)
    {
        // Reivindica e lê em um único comando atômico:
        // - UPDLOCK: trava as linhas lidas até o UPDATE, ninguém as reivindica no meio;
        // - READPAST: pula linhas travadas por outra instância em vez de esperar;
        // - ROWLOCK: trava por linha, sem bloquear os INSERTs da API;
        // - OUTPUT: devolve as linhas atualizadas, sem precisar de transação aberta durante a publicação.
        // Os valores interpolados viram parâmetros SQL (não há concatenação de strings).
        return await db.OutboxMessages
            .FromSql($"""
                WITH batch AS (
                    SELECT TOP ({batchSize}) *
                    FROM OutboxMessages WITH (ROWLOCK, UPDLOCK, READPAST)
                    WHERE PublishedAt IS NULL
                      AND AvailableAt <= {now}
                      AND (LockedUntil IS NULL OR LockedUntil < {now})
                    ORDER BY AvailableAt
                )
                UPDATE batch
                SET LockedBy = {lockedBy}, LockedUntil = {lockedUntil}
                OUTPUT inserted.*
                """)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> MarkPublishedAsync(Guid id, string lockedBy, DateTime publishedAt, CancellationToken cancellationToken)
    {
        // Só marca se o lease ainda for desta instância. LockedBy é mantido como registro de quem publicou.
        var rows = await db.OutboxMessages
            .Where(o => o.Id == id && o.LockedBy == lockedBy && o.PublishedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.PublishedAt, publishedAt)
                .SetProperty(o => o.LockedUntil, (DateTime?)null), cancellationToken);
        return rows == 1;
    }

    // Uma ida ao banco (GROUP BY constante), usando o índice filtrado
    // IX_OutboxMessages_AvailableAt (PublishedAt IS NULL).
    public async Task<OutboxBacklog> GetBacklogAsync(DateTime now, CancellationToken cancellationToken)
    {
        var result = await db.OutboxMessages
            .Where(o => o.PublishedAt == null && o.AvailableAt <= now)
            .GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Oldest = g.Min(o => (DateTime?)o.AvailableAt) })
            .SingleOrDefaultAsync(cancellationToken);

        return result is null ? new OutboxBacklog(0, null) : new OutboxBacklog(result.Count, result.Oldest);
    }

    public Task MarkFailedAsync(Guid id, string lockedBy, string error, CancellationToken cancellationToken) =>
        db.OutboxMessages
            .Where(o => o.Id == id && o.LockedBy == lockedBy && o.PublishedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(o => o.PublishAttempts, o => o.PublishAttempts + 1)
                .SetProperty(o => o.LastError, error)
                // Libera o lease: o evento volta a ser elegível na próxima varredura.
                .SetProperty(o => o.LockedUntil, (DateTime?)null), cancellationToken);
}
