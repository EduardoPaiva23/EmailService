using EmailService.Application.Messaging;
using EmailService.Application.UseCases.DataRetention;
using EmailService.Domain.Entities;
using EmailService.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EmailService.IntegrationTests.Persistence;

/// <summary>Limpeza contra o SQL Server real: DELETE em lotes e cascata das chaves estrangeiras.</summary>
[Collection(SqlServerCollection.Name)]
public sealed class DataRetentionTests(SqlServerFixture sql)
{
    private static readonly DateTime Now = DateTime.UtcNow;

    [Fact]
    public async Task RemovesOnlyExpiredData_InBatches_WithCascade()
    {
        var client = await sql.CreateClientAsync();

        // E-mails: só o finalizado e antigo sai; tentativas e chave dele vão junto.
        var oldSent = NewEmail(client.Id, Now.AddDays(-100));
        Finish(oldSent, Now.AddDays(-100), sent: true);
        var oldSentAttempt = EmailAttempt.Start(oldSent.Id, 1, Now.AddDays(-100), "w");
        var oldSentKey = IdempotencyKey.Create(client.Id, "k-" + Guid.NewGuid(), "hash", oldSent.Id,
            Now.AddDays(-100), TimeSpan.FromDays(365)); // ainda válida: sai pela cascata, não pela expiração
        var oldFailed = NewEmail(client.Id, Now.AddDays(-95));
        Finish(oldFailed, Now.AddDays(-95), sent: false);
        var oldPending = NewEmail(client.Id, Now.AddDays(-100)); // não finalizado: fica
        var recentSent = NewEmail(client.Id, Now.AddDays(-1));
        Finish(recentSent, Now.AddDays(-1), sent: true);

        // Chaves de idempotência: só a vencida sai.
        var expiredKey = IdempotencyKey.Create(client.Id, "k-" + Guid.NewGuid(), "hash", recentSent.Id,
            Now.AddDays(-3), TimeSpan.FromDays(1));
        var validKey = IdempotencyKey.Create(client.Id, "k-" + Guid.NewGuid(), "hash", recentSent.Id,
            Now, TimeSpan.FromDays(1));

        // Outbox: só a publicada há mais de 7 dias sai; pendente nunca sai.
        var oldPublished = NewEvent(oldSent, Now.AddDays(-10));
        var recentPublished = NewEvent(recentSent, Now.AddDays(-1));
        var oldPending_ = NewEvent(oldPending, Now.AddDays(-10));

        await using (var scope = sql.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Emails.AddRange(oldSent, oldFailed, oldPending, recentSent);
            db.EmailAttempts.Add(oldSentAttempt);
            db.IdempotencyKeys.AddRange(oldSentKey, expiredKey, validKey);
            db.OutboxMessages.AddRange(oldPublished, recentPublished, oldPending_);
            await db.SaveChangesAsync();

            // PublishedAt é gravado pelo Dispatcher; aqui, direto no banco.
            await db.OutboxMessages.Where(o => o.Id == oldPublished.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.PublishedAt, Now.AddDays(-10)));
            await db.OutboxMessages.Where(o => o.Id == recentPublished.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.PublishedAt, Now.AddDays(-1)));
        }

        await using (var scope = sql.CreateScope())
        {
            var handler = new DataRetentionHandler(
                scope.ServiceProvider.GetRequiredService<EmailService.Application.Abstractions.Persistence.IDataRetentionStore>(),
                new DataRetentionOptions { BatchSize = 1, PauseBetweenBatches = TimeSpan.Zero },
                TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<DataRetentionHandler>.Instance);

            // Lote de 1: o loop precisa repetir até um lote vir incompleto.
            var result = await handler.RunAsync();
            Assert.True(result.Emails >= 2);
            Assert.True(result.OutboxMessages >= 1);
        }

        await using (var scope = sql.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var emailIds = await db.Emails.Select(e => e.Id).ToListAsync();
            Assert.DoesNotContain(oldSent.Id, emailIds);
            Assert.DoesNotContain(oldFailed.Id, emailIds);
            Assert.Contains(oldPending.Id, emailIds);
            Assert.Contains(recentSent.Id, emailIds);

            Assert.False(await db.EmailAttempts.AnyAsync(a => a.Id == oldSentAttempt.Id)); // cascata
            var keys = await db.IdempotencyKeys.Select(k => k.Key).ToListAsync();
            Assert.DoesNotContain(oldSentKey.Key, keys); // cascata
            Assert.DoesNotContain(expiredKey.Key, keys);
            Assert.Contains(validKey.Key, keys);

            var events = await db.OutboxMessages.Select(o => o.Id).ToListAsync();
            Assert.DoesNotContain(oldPublished.Id, events);
            Assert.Contains(recentPublished.Id, events);
            Assert.Contains(oldPending_.Id, events);
        }
    }

    private static Email NewEmail(Guid clientId, DateTime createdAt) =>
        Email.Create(clientId, Guid.NewGuid(), "a@example.com", "Assunto", "Corpo", false, 5, createdAt);

    private static void Finish(Email email, DateTime at, bool sent)
    {
        email.StartProcessing(at, at.AddMinutes(2));
        if (sent) email.MarkSent(at.AddSeconds(1), "prov");
        else email.MarkFailed(at.AddSeconds(1), "erro");
    }

    private static OutboxMessage NewEvent(Email email, DateTime at) => SendEmailMessage.ToOutbox(email, at, at);
}
