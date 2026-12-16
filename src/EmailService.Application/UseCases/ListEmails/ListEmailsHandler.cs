using EmailService.Application.Abstractions.Persistence;
using EmailService.Application.UseCases.GetEmailStatus;
using EmailService.Domain.Enums;
using FluentValidation;

namespace EmailService.Application.UseCases.ListEmails;

/// <summary>
/// Histórico de e-mails do cliente, do mais novo para o mais antigo.
/// <paramref name="CreatedFrom"/> é inclusivo e <paramref name="CreatedTo"/> exclusivo.
/// </summary>
public sealed record ListEmailsQuery(
    Guid ClientId,
    EmailStatus? Status,
    DateTime? CreatedFrom,
    DateTime? CreatedTo,
    string? Cursor,
    int Limit = ListEmailsQuery.DefaultLimit)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;
}

/// <summary><see cref="NextCursor"/> nulo: não há mais páginas.</summary>
public sealed record EmailPage(IReadOnlyList<EmailStatusResult> Items, string? NextCursor);

public sealed class ListEmailsQueryValidator : AbstractValidator<ListEmailsQuery>
{
    public ListEmailsQueryValidator()
    {
        RuleFor(q => q.Limit).InclusiveBetween(1, ListEmailsQuery.MaxLimit);

        RuleFor(q => q.Status).IsInEnum().When(q => q.Status is not null);

        RuleFor(q => q.CreatedTo)
            .GreaterThan(q => q.CreatedFrom)
            .When(q => q.CreatedFrom is not null && q.CreatedTo is not null)
            .WithMessage("'createdTo' deve ser posterior a 'createdFrom'.");

        RuleFor(q => q.Cursor)
            .Must(c => EmailListCursor.TryParse(c, out _))
            .When(q => q.Cursor is not null)
            .WithMessage("Cursor inválido. Use o valor de 'nextCursor' da página anterior.");
    }
}

public sealed class ListEmailsHandler(IEmailRepository emails)
{
    /// <summary>A query precisa ter passado pelo <see cref="ListEmailsQueryValidator"/>.</summary>
    public async Task<EmailPage> HandleAsync(ListEmailsQuery query, CancellationToken cancellationToken = default)
    {
        EmailListCursor.TryParse(query.Cursor, out var after);

        // Pede um item a mais: se ele vier, existe próxima página. Assim não é
        // preciso um COUNT(*), que ficaria caro numa tabela grande.
        var rows = await emails.ListAsync(
            new EmailListCriteria(query.ClientId, query.Status, query.CreatedFrom, query.CreatedTo, after, query.Limit + 1),
            cancellationToken);

        if (rows.Count <= query.Limit)
            return new EmailPage(rows, NextCursor: null);

        var page = rows.Take(query.Limit).ToList();
        var last = page[^1];
        return new EmailPage(page, new EmailListCursor(last.CreatedAt, last.Id).Encode());
    }
}
