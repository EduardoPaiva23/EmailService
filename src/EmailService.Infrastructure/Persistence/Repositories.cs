using EmailService.Domain.Enums;
using EmailService.Application.Abstractions.Persistence;
using EmailService.Application.Exceptions;
using EmailService.Application.UseCases.GetEmailStatus;
using EmailService.Domain.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace EmailService.Infrastructure.Persistence;

internal sealed class EmailRepository(AppDbContext db) : IEmailRepository
{
    public void Add(Email email) => db.Emails.Add(email);

    public void AddAttempt(EmailAttempt attempt) => db.EmailAttempts.Add(attempt);

    public Task<Email?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
        db.Emails.SingleOrDefaultAsync(e => e.Id == id, cancellationToken);

    // Keyset pagination: em vez de OFFSET (que lê e descarta todas as linhas
    // anteriores), filtra "depois do cursor" e usa o índice
    // IX_Emails_ClientId_CreatedAt, que já está em CreatedAt DESC. O custo de
    // uma página é o mesmo na primeira e na milésima.
    public async Task<IReadOnlyList<EmailStatusResult>> ListAsync(
        EmailListCriteria criteria, CancellationToken cancellationToken = default)
    {
        var query = db.Emails.AsNoTracking().Where(e => e.ClientId == criteria.ClientId);

        if (criteria.Status is { } status)
            query = query.Where(e => e.Status == status);
        if (criteria.CreatedFrom is { } from)
            query = query.Where(e => e.CreatedAt >= from);
        if (criteria.CreatedTo is { } to)
            query = query.Where(e => e.CreatedAt < to);

        if (criteria.After is { } after)
        {
            // "Depois" na ordem DESC = mais antigo, ou mesmo instante com Id menor.
            // A comparação de Guid é feita pelo SQL Server, com a mesma regra do
            // ORDER BY abaixo; por isso as duas são sempre coerentes.
            query = query.Where(e =>
                e.CreatedAt < after.CreatedAt ||
                (e.CreatedAt == after.CreatedAt && e.Id < after.Id));
        }

        return await query
            .OrderByDescending(e => e.CreatedAt)
            .ThenByDescending(e => e.Id)
            .Take(criteria.Take)
            .Select(e => new EmailStatusResult(
                e.Id, e.Status, e.Recipient, e.Subject, e.Attempts,
                e.CreatedAt, e.UpdatedAt, e.SentAt, e.LastError))
            .ToListAsync(cancellationToken);
    }

    // Usa o índice filtrado IX_Emails_LockedUntil (Status = Processing).
    public async Task<IReadOnlyList<Guid>> GetAbandonedIdsAsync(
        DateTime now, int maxCount, CancellationToken cancellationToken = default) =>
        await db.Emails
            .Where(e => e.Status == EmailStatus.Processing && e.LockedUntil < now)
            .OrderBy(e => e.LockedUntil)
            .Select(e => e.Id)
            .Take(maxCount)
            .ToListAsync(cancellationToken);

    public Task<EmailAttempt?> GetOpenAttemptAsync(Guid emailId, CancellationToken cancellationToken = default) =>
        db.EmailAttempts
            .Where(a => a.EmailId == emailId && a.FinishedAt == null)
            .OrderByDescending(a => a.AttemptNumber)
            .FirstOrDefaultAsync(cancellationToken);
}

internal sealed class OutboxRepository(AppDbContext db) : IOutboxRepository
{
    public void Add(OutboxMessage message) => db.OutboxMessages.Add(message);
}

internal sealed class IdempotencyKeyRepository(AppDbContext db) : IIdempotencyKeyRepository
{
    public void Add(IdempotencyKey key) => db.IdempotencyKeys.Add(key);

    public void Update(IdempotencyKey key) => db.IdempotencyKeys.Update(key);

    // Sem rastreamento: depois de uma DuplicateKeyException, o contexto ainda
    // rastreia a chave que falhou ao gravar, e uma consulta rastreada
    // devolveria essa instância em vez da linha vencedora do banco.
    public Task<IdempotencyKey?> GetAsync(Guid clientId, string key, CancellationToken cancellationToken = default) =>
        db.IdempotencyKeys.AsNoTracking()
            .SingleOrDefaultAsync(k => k.ClientId == clientId && k.Key == key, cancellationToken);
}

internal sealed class ApiClientRepository(AppDbContext db) : IApiClientRepository
{
    public void Add(ApiClient client) => db.ApiClients.Add(client);

    public Task<ApiClient?> GetByKeyPrefixAsync(string keyPrefix, CancellationToken cancellationToken = default) =>
        db.ApiClients.SingleOrDefaultAsync(c => c.KeyPrefix == keyPrefix, cancellationToken);
}

/// <summary>
/// O SaveChanges do EF Core grava todas as alterações rastreadas em uma
/// única transação: ou tudo é persistido, ou nada é.
/// </summary>
internal sealed class UnitOfWork(AppDbContext db) : IUnitOfWork
{
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            throw new ConcurrencyConflictException(
                "O registro foi alterado por outro processo depois de ser lido.", ex);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2627 or 2601 })
        {
            // 2627: violação de PK/UNIQUE constraint; 2601: violação de índice único.
            throw new DuplicateKeyException("A gravação violou uma chave única.", ex);
        }
    }
}
