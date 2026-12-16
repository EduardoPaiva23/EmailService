using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using EmailService.Application.Messaging;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;
using EmailService.Infrastructure.Persistence;
using EmailService.IntegrationTests.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EmailService.IntegrationTests.Api;

/// <summary>Etapa 8: listagem, cancelamento e retry manual pela API real, com SQL Server real.</summary>
[Collection(SqlServerCollection.Name)]
public sealed class EmailOperationsApiTests(SqlServerFixture fixture) : IAsyncLifetime
{
    private static readonly DateTime T0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private EmailApiFactory _factory = null!;

    public Task InitializeAsync()
    {
        _factory = new EmailApiFactory(fixture.ConnectionString);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private sealed record Item(Guid Id, EmailStatus Status, int Attempts, DateTime CreatedAt);
    private sealed record Page(List<Item> Items, string? NextCursor);

    private HttpClient Client(string apiKey)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    /// <summary>Grava um e-mail direto no banco, no status e no instante pedidos.</summary>
    private async Task<Email> SeedAsync(Guid clientId, EmailStatus status, DateTime createdAt)
    {
        var email = Email.Create(clientId, Guid.NewGuid(), "a@example.com", "Assunto", "Corpo", false, 2, createdAt);
        if (status is EmailStatus.Processing or EmailStatus.Sent or EmailStatus.Failed)
            email.StartProcessing(createdAt, createdAt.AddMinutes(1));
        if (status == EmailStatus.Sent) email.MarkSent(createdAt, "id");
        if (status == EmailStatus.Failed) email.MarkFailed(createdAt, "550 mailbox unavailable");
        if (status == EmailStatus.Cancelled) email.Cancel(createdAt);

        await using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Emails.Add(email);
        await db.SaveChangesAsync();
        return email;
    }

    private async Task<Email> ReloadAsync(Guid id)
    {
        await using var scope = fixture.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Emails.AsNoTracking().SingleAsync(e => e.Id == id);
    }

    private static async Task<Page> ReadPageAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Page>(Json))!;
    }

    // ---------- GET /api/v1/emails ----------

    [Fact]
    public async Task List_WalksAllPagesInOrder_IncludingSameInstantTies()
    {
        var (client, apiKey) = await fixture.CreateClientWithKeyAsync();
        var seeded = new List<Email>();
        // Com limit=3, a ordem é [4, 3, 1a] [1b, 1c, 0]: o empate em 1 fica
        // dividido entre as páginas, e só o Id no cursor separa 1a de 1b/1c.
        foreach (var minute in new[] { 0, 1, 1, 1, 3, 4 })
            seeded.Add(await SeedAsync(client.Id, EmailStatus.Pending, T0.AddMinutes(minute)));

        var seen = new List<Item>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var url = "/api/v1/emails?limit=3" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = await ReadPageAsync(await Client(apiKey).GetAsync(url));
            seen.AddRange(page.Items);
            cursor = page.NextCursor;
            pages++;
        } while (cursor is not null);

        // Nenhum repetido, nenhum faltando, e do mais novo para o mais antigo.
        Assert.Equal(2, pages);
        Assert.Equal(seeded.Select(e => e.Id).Order(), seen.Select(i => i.Id).Order());
        Assert.Equal(seen.OrderByDescending(i => i.CreatedAt).Select(i => i.CreatedAt), seen.Select(i => i.CreatedAt));
    }

    [Fact]
    public async Task List_FiltersByStatusAndPeriod()
    {
        var (client, apiKey) = await fixture.CreateClientWithKeyAsync();
        await SeedAsync(client.Id, EmailStatus.Failed, T0.AddHours(-1));          // antes
        var inside = await SeedAsync(client.Id, EmailStatus.Failed, T0.AddMinutes(30));
        await SeedAsync(client.Id, EmailStatus.Sent, T0.AddMinutes(30));          // outro status
        await SeedAsync(client.Id, EmailStatus.Failed, T0.AddHours(1));           // fim é exclusivo

        var from = Uri.EscapeDataString("2026-06-01T09:00:00-03:00"); // = 12:00Z, com fuso
        var to = Uri.EscapeDataString("2026-06-01T13:00:00Z");
        var page = await ReadPageAsync(await Client(apiKey).GetAsync(
            $"/api/v1/emails?status=Failed&createdFrom={from}&createdTo={to}"));

        Assert.Equal([inside.Id], page.Items.Select(i => i.Id));
        Assert.Null(page.NextCursor);
    }

    [Fact]
    public async Task List_OnlyShowsTheCallersEmails()
    {
        var (owner, ownerKey) = await fixture.CreateClientWithKeyAsync();
        var (_, otherKey) = await fixture.CreateClientWithKeyAsync();
        await SeedAsync(owner.Id, EmailStatus.Pending, T0);

        var page = await ReadPageAsync(await Client(otherKey).GetAsync("/api/v1/emails"));
        Assert.Empty(page.Items);
        Assert.Single((await ReadPageAsync(await Client(ownerKey).GetAsync("/api/v1/emails"))).Items);
    }

    [Theory]
    [InlineData("?cursor=nao-e-um-cursor", "Cursor")]
    [InlineData("?limit=0", "Limit")]
    [InlineData("?limit=101", "Limit")]
    [InlineData("?createdFrom=2026-06-02T00:00:00Z&createdTo=2026-06-01T00:00:00Z", "CreatedTo")]
    [InlineData("?status=Inexistente", "status")]
    public async Task List_InvalidQuery_Returns400(string query, string field)
    {
        var (_, apiKey) = await fixture.CreateClientWithKeyAsync();

        var response = await Client(apiKey).GetAsync("/api/v1/emails" + query);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>();
        Assert.Contains(field, problem!.Errors.Keys, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task List_WithoutApiKey_Returns401()
    {
        var response = await _factory.CreateClient().GetAsync("/api/v1/emails");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // ---------- POST /api/v1/emails/{id}/cancel ----------

    [Fact]
    public async Task Cancel_Pending_Returns200AndPersistsCancelled()
    {
        var (client, apiKey) = await fixture.CreateClientWithKeyAsync();
        var email = await SeedAsync(client.Id, EmailStatus.Pending, T0);

        var response = await Client(apiKey).PostAsync($"/api/v1/emails/{email.Id}/cancel", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(EmailStatus.Cancelled, (await response.Content.ReadFromJsonAsync<Item>(Json))!.Status);
        Assert.Equal(EmailStatus.Cancelled, (await ReloadAsync(email.Id)).Status);
    }

    [Theory]
    [InlineData(EmailStatus.Processing)]
    [InlineData(EmailStatus.Sent)]
    [InlineData(EmailStatus.Failed)]
    [InlineData(EmailStatus.Cancelled)]
    public async Task Cancel_NotPending_Returns409AndKeepsStatus(EmailStatus status)
    {
        var (client, apiKey) = await fixture.CreateClientWithKeyAsync();
        var email = await SeedAsync(client.Id, status, T0);

        var response = await Client(apiKey).PostAsync($"/api/v1/emails/{email.Id}/cancel", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(status, (await ReloadAsync(email.Id)).Status);
    }

    [Fact]
    public async Task Cancel_EmailOfAnotherClient_Returns404AndKeepsStatus()
    {
        var (owner, _) = await fixture.CreateClientWithKeyAsync();
        var (_, otherKey) = await fixture.CreateClientWithKeyAsync();
        var email = await SeedAsync(owner.Id, EmailStatus.Pending, T0);

        var response = await Client(otherKey).PostAsync($"/api/v1/emails/{email.Id}/cancel", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(EmailStatus.Pending, (await ReloadAsync(email.Id)).Status);
    }

    // ---------- POST /api/v1/emails/{id}/retry ----------

    [Fact]
    public async Task Retry_Failed_Returns202_PendingWithOutboxEvent()
    {
        var (client, apiKey) = await fixture.CreateClientWithKeyAsync();
        var email = await SeedAsync(client.Id, EmailStatus.Failed, T0);

        var response = await Client(apiKey).PostAsync($"/api/v1/emails/{email.Id}/retry", null);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal($"/api/v1/emails/{email.Id}", response.Headers.Location?.OriginalString);

        var stored = await ReloadAsync(email.Id);
        Assert.Equal(EmailStatus.Pending, stored.Status);
        Assert.Equal(1, stored.Attempts);                  // o histórico continua
        Assert.True(stored.MaxAttempts > stored.Attempts); // e há tentativas novas

        await using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.OutboxMessages.AnyAsync(o =>
            o.Type == SendEmailMessage.Type && o.PublishedAt == null && o.Payload.Contains(email.Id.ToString())));
    }

    [Theory]
    [InlineData(EmailStatus.Pending)]
    [InlineData(EmailStatus.Processing)]
    [InlineData(EmailStatus.Sent)]
    [InlineData(EmailStatus.Cancelled)]
    public async Task Retry_NotFailed_Returns409WithoutOutboxEvent(EmailStatus status)
    {
        var (client, apiKey) = await fixture.CreateClientWithKeyAsync();
        var email = await SeedAsync(client.Id, status, T0);

        var response = await Client(apiKey).PostAsync($"/api/v1/emails/{email.Id}/retry", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        await using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.OutboxMessages.AnyAsync(o => o.Payload.Contains(email.Id.ToString())));
    }

    [Fact]
    public async Task Retry_EmailOfAnotherClient_Returns404()
    {
        var (owner, _) = await fixture.CreateClientWithKeyAsync();
        var (_, otherKey) = await fixture.CreateClientWithKeyAsync();
        var email = await SeedAsync(owner.Id, EmailStatus.Failed, T0);

        var response = await Client(otherKey).PostAsync($"/api/v1/emails/{email.Id}/retry", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(EmailStatus.Failed, (await ReloadAsync(email.Id)).Status);
    }
}
