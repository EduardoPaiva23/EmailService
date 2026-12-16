using EmailService.Application.UseCases.ListEmails;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;

namespace EmailService.UnitTests.Application;

public class ListEmailsHandlerTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly Guid ClientA = Guid.NewGuid();

    private readonly InMemoryStore _store = new();

    private ListEmailsHandler Handler() => new(_store);

    private Email Seed(Guid clientId, DateTime createdAt, bool failed = false)
    {
        var email = Email.Create(clientId, Guid.NewGuid(), "a@example.com", "Assunto", "Corpo", false, 1, createdAt);
        if (failed)
        {
            email.StartProcessing(createdAt, createdAt.AddMinutes(1));
            email.MarkFailed(createdAt, "550");
        }
        _store.Emails.Add(email);
        return email;
    }

    private static ListEmailsQuery Query(string? cursor = null, int limit = 2, EmailStatus? status = null,
        DateTime? from = null, DateTime? to = null) =>
        new(ClientA, status, from, to, cursor, limit);

    // ---------- Cursor ----------

    [Fact]
    public void Cursor_RoundTrips()
    {
        var cursor = new EmailListCursor(T0.AddTicks(12345), Guid.NewGuid());

        Assert.True(EmailListCursor.TryParse(cursor.Encode(), out var parsed));
        Assert.Equal(cursor, parsed);
        Assert.Equal(DateTimeKind.Utc, parsed.Value.CreatedAt.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("nao-e-um-cursor")]
    [InlineData("AAAA")]                                   // Base64 válido, tamanho errado
    [InlineData("_____________________________________w")] // 28 bytes
    [InlineData("__________8AAAAAAAAAAAAAAAAAAAAA")]       // 24 bytes, ticks fora do intervalo
    public void Cursor_RejectsGarbage(string text) =>
        Assert.False(EmailListCursor.TryParse(text, out _));

    // ---------- Paginação ----------

    [Fact]
    public async Task WalksAllPages_NewestFirst_WithoutGapsOrRepeats()
    {
        // Três e-mails no mesmo instante, divididos entre páginas:
        // [3, 2a] [2b, 2c] [1]. Só o Id no cursor separa 2a de 2b e 2c.
        var expected = new[]
        {
            Seed(ClientA, T0.AddMinutes(1)), Seed(ClientA, T0.AddMinutes(2)), Seed(ClientA, T0.AddMinutes(2)),
            Seed(ClientA, T0.AddMinutes(2)), Seed(ClientA, T0.AddMinutes(3))
        }
        .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Select(e => e.Id).ToList();

        var seen = new List<Guid>();
        var pages = 0;
        string? cursor = null;
        do
        {
            var page = await Handler().HandleAsync(Query(cursor));
            seen.AddRange(page.Items.Select(i => i.Id));
            cursor = page.NextCursor;
            pages++;
        } while (cursor is not null);

        Assert.Equal(expected, seen);
        Assert.Equal(3, pages); // 2 + 2 + 1
    }

    [Fact]
    public async Task ExactlyFullLastPage_HasNoNextCursor()
    {
        Seed(ClientA, T0);
        Seed(ClientA, T0.AddMinutes(1));

        var page = await Handler().HandleAsync(Query(limit: 2));

        Assert.Equal(2, page.Items.Count);
        Assert.Null(page.NextCursor); // o "+1" não veio: não há próxima página vazia
    }

    // ---------- Filtros e isolamento ----------

    [Fact]
    public async Task OnlyReturnsEmailsOfTheClient()
    {
        var own = Seed(ClientA, T0);
        Seed(Guid.NewGuid(), T0);

        var page = await Handler().HandleAsync(Query(limit: 10));

        Assert.Equal([own.Id], page.Items.Select(i => i.Id));
    }

    [Fact]
    public async Task FiltersByStatusAndPeriod_FromInclusive_ToExclusive()
    {
        Seed(ClientA, T0.AddMinutes(-1), failed: true);              // antes do período
        var atStart = Seed(ClientA, T0, failed: true);               // no início: entra
        Seed(ClientA, T0.AddMinutes(5));                             // Pending: fora do status
        var inside = Seed(ClientA, T0.AddMinutes(9), failed: true);
        Seed(ClientA, T0.AddMinutes(10), failed: true);              // no fim: não entra

        var page = await Handler().HandleAsync(
            Query(limit: 10, status: EmailStatus.Failed, from: T0, to: T0.AddMinutes(10)));

        Assert.Equal([inside.Id, atStart.Id], page.Items.Select(i => i.Id));
    }

    // ---------- Validação ----------

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    public void Validator_RejectsLimitOutOfRange(int limit) =>
        Assert.False(new ListEmailsQueryValidator().Validate(Query(limit: limit)).IsValid);

    [Fact]
    public void Validator_RejectsInvertedPeriodAndBadCursor()
    {
        var validator = new ListEmailsQueryValidator();

        Assert.False(validator.Validate(Query(from: T0, to: T0)).IsValid);
        Assert.False(validator.Validate(Query(cursor: "lixo")).IsValid);
        Assert.False(validator.Validate(Query(status: (EmailStatus)99)).IsValid);
        Assert.True(validator.Validate(Query(from: T0, to: T0.AddDays(1), status: EmailStatus.Sent)).IsValid);
    }
}
