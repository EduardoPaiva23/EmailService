using EmailService.Application.UseCases.GetEmailStatus;
using EmailService.Application.UseCases.ListEmails;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;

namespace EmailService.Application.Abstractions.Persistence;

/// <summary>Filtros da listagem; <see cref="After"/> é a posição do cursor (exclusiva).</summary>
public sealed record EmailListCriteria(
    Guid ClientId,
    EmailStatus? Status,
    DateTime? CreatedFrom,
    DateTime? CreatedTo,
    EmailListCursor? After,
    int Take);

// Os repositórios só preparam alterações; nada é gravado até
// IUnitOfWork.SaveChangesAsync, que persiste tudo em uma única transação.

public interface IEmailRepository
{
    void Add(Email email);
    void AddAttempt(EmailAttempt attempt);
    Task<Email?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// E-mails do cliente em ordem <c>CreatedAt DESC, Id DESC</c>, sem rastreamento
    /// e sem o corpo (projeção direto para o resultado).
    /// </summary>
    Task<IReadOnlyList<EmailStatusResult>> ListAsync(EmailListCriteria criteria, CancellationToken cancellationToken = default);

    /// <summary>Ids de e-mails em Processing com o lease vencido, os mais antigos primeiro.</summary>
    Task<IReadOnlyList<Guid>> GetAbandonedIdsAsync(DateTime now, int maxCount, CancellationToken cancellationToken = default);

    /// <summary>Tentativa ainda sem resultado (FinishedAt nulo), com rastreamento para ser finalizada.</summary>
    Task<EmailAttempt?> GetOpenAttemptAsync(Guid emailId, CancellationToken cancellationToken = default);
}

public interface IOutboxRepository
{
    void Add(OutboxMessage message);
}

public interface IIdempotencyKeyRepository
{
    void Add(IdempotencyKey key);

    /// <summary>Marca uma chave lida por <see cref="GetAsync"/> como alterada.</summary>
    void Update(IdempotencyKey key);

    /// <summary>Lê a chave direto do banco, sem rastreamento.</summary>
    Task<IdempotencyKey?> GetAsync(Guid clientId, string key, CancellationToken cancellationToken = default);
}

public interface IApiClientRepository
{
    void Add(ApiClient client);
    Task<ApiClient?> GetByKeyPrefixAsync(string keyPrefix, CancellationToken cancellationToken = default);
}
