using EmailService.Application.Abstractions.Messaging;
using EmailService.Domain.Entities;
using EmailService.Infrastructure.Persistence;
using EmailService.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EmailService.IntegrationTests.Observability;

[Collection(SqlServerCollection.Name)]
public sealed class OutboxBacklogTests(SqlServerFixture fixture)
{
    // Datas no ano 2000: o banco é compartilhado entre os testes, e os eventos
    // dos outros testes têm datas posteriores, então não entram na conta.
    private static readonly DateTime Now = new(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task CountsOnlyDueUnpublishedEvents_AndFindsTheOldest()
    {
        var oldest = OutboxMessage.Create("SendEmail", "{}", Now.AddHours(-3), Now.AddHours(-2));
        var due = OutboxMessage.Create("SendEmail", "{}", Now.AddHours(-1), Now.AddHours(-1));
        var scheduled = OutboxMessage.Create("SendEmail", "{}", Now, Now.AddMinutes(30)); // retry futuro
        var published = OutboxMessage.Create("SendEmail", "{}", Now.AddHours(-5), Now.AddHours(-5));

        await using (var scope = fixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.OutboxMessages.AddRange(oldest, due, scheduled, published);
            await db.SaveChangesAsync();
            await db.OutboxMessages.Where(o => o.Id == published.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.PublishedAt, Now.AddHours(-4)));
        }

        await using var query = fixture.CreateScope();
        try
        {
            var backlog = await query.ServiceProvider.GetRequiredService<IOutboxStore>()
                .GetBacklogAsync(Now, CancellationToken.None);

            Assert.Equal(new OutboxBacklog(2, Now.AddHours(-2)), backlog);
        }
        finally
        {
            // Eventos "devidos" e inválidos: o Dispatcher de outro teste os publicaria.
            Guid[] ids = [oldest.Id, due.Id, scheduled.Id, published.Id];
            await query.ServiceProvider.GetRequiredService<AppDbContext>().OutboxMessages
                .Where(o => ids.Contains(o.Id)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task NoDueEvents_ReturnsZeroAndNoOldest()
    {
        await using var scope = fixture.CreateScope();

        var backlog = await scope.ServiceProvider.GetRequiredService<IOutboxStore>()
            .GetBacklogAsync(new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc), CancellationToken.None);

        Assert.Equal(new OutboxBacklog(0, null), backlog);
    }
}
