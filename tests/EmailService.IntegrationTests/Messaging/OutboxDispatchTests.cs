using System.Text;
using EmailService.Application.Abstractions.Messaging;
using EmailService.Application.Messaging;
using EmailService.Domain.Entities;
using EmailService.Infrastructure.Messaging;
using EmailService.Infrastructure.Persistence;
using EmailService.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using RabbitMQ.Client;

namespace EmailService.IntegrationTests.Messaging;

[Collection(SqlServerCollection.Name)]
public sealed class OutboxDispatchTests(SqlServerFixture sql, RabbitMqFixture rabbit)
    : IClassFixture<RabbitMqFixture>, IAsyncLifetime
{
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        var settings = new Dictionary<string, string?>(rabbit.Settings)
        {
            ["ConnectionStrings:EmailServiceDb"] = sql.ConnectionString
        };
        _provider = SqlServerFixture.BuildProvider(settings);

        // Cada teste começa com a topologia declarada (idempotente) e a fila vazia.
        await using var connection = await rabbit.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        await RabbitMqTopology.DeclareAsync(channel, deliveryLimit: 5, CancellationToken.None);
        await channel.QueuePurgeAsync(RabbitMqTopology.SendQueue);
    }

    public async Task DisposeAsync() => await _provider.DisposeAsync();

    private OutboxDispatcher Dispatcher(IServiceProvider services, string instanceId = "test-instance") => new(
        services.GetRequiredService<IOutboxStore>(),
        services.GetRequiredService<IMessagePublisher>(),
        TimeProvider.System,
        new OutboxDispatcherOptions { InstanceId = instanceId, BatchSize = 50 },
        NullLogger<OutboxDispatcher>.Instance);

    private async Task<OutboxMessage> InsertEventAsync(DateTime? availableAt = null, Guid? correlationId = null)
    {
        var now = DateTime.UtcNow;
        var payload = new SendEmailMessage(Guid.NewGuid(), correlationId ?? Guid.NewGuid(), now).ToJson();
        var message = OutboxMessage.Create(SendEmailMessage.Type, payload, now, availableAt ?? now);

        await using var scope = _provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.OutboxMessages.Add(message);
        await db.SaveChangesAsync();
        return message;
    }

    private async Task<OutboxMessage> ReloadAsync(Guid id)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .OutboxMessages.AsNoTracking().SingleAsync(o => o.Id == id);
    }

    private async Task<List<BasicGetResult>> DrainQueueAsync()
    {
        await using var connection = await rabbit.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        var messages = new List<BasicGetResult>();
        while (await channel.BasicGetAsync(RabbitMqTopology.SendQueue, autoAck: true) is { } result)
            messages.Add(result);
        return messages;
    }

    private async Task DispatchAllAsync(IServiceProvider services, string instanceId = "test-instance")
    {
        // Eventos pendentes de outros testes (ex.: da API) também são publicados.
        while ((await Dispatcher(services, instanceId).DispatchBatchAsync()).Published > 0) { }
    }

    [Fact]
    public async Task PendingEvent_IsPublishedPersistentWithMetadata_AndMarked()
    {
        var correlationId = Guid.NewGuid();
        var outbox = await InsertEventAsync(correlationId: correlationId);

        await using (var scope = _provider.CreateAsyncScope())
            await DispatchAllAsync(scope.ServiceProvider);

        var messages = await DrainQueueAsync();
        var received = Assert.Single(messages, m => m.BasicProperties.MessageId == outbox.Id.ToString());
        Assert.Equal(outbox.Payload, Encoding.UTF8.GetString(received.Body.Span));
        Assert.Equal(SendEmailMessage.Type, received.BasicProperties.Type);
        Assert.Equal("application/json", received.BasicProperties.ContentType);
        Assert.Equal(correlationId.ToString(), received.BasicProperties.CorrelationId);
        Assert.Equal(DeliveryModes.Persistent, received.BasicProperties.DeliveryMode);

        var stored = await ReloadAsync(outbox.Id);
        Assert.NotNull(stored.PublishedAt);
        Assert.Null(stored.LockedUntil);
    }

    [Fact]
    public async Task EventAvailableInTheFuture_IsNotPublishedYet()
    {
        var future = await InsertEventAsync(availableAt: DateTime.UtcNow.AddHours(1));

        await using (var scope = _provider.CreateAsyncScope())
            await DispatchAllAsync(scope.ServiceProvider);

        Assert.DoesNotContain(await DrainQueueAsync(), m => m.BasicProperties.MessageId == future.Id.ToString());
        var stored = await ReloadAsync(future.Id);
        Assert.Null(stored.PublishedAt);
        Assert.Null(stored.LockedBy);
    }

    [Fact]
    public async Task TwoConcurrentDispatchers_NeverPublishTheSameEvent()
    {
        var events = new List<OutboxMessage>();
        for (var i = 0; i < 60; i++)
            events.Add(await InsertEventAsync());

        // Duas "instâncias" independentes, cada uma com seu escopo (DbContext e publisher próprios).
        await using var providerB = SqlServerFixture.BuildProvider(new Dictionary<string, string?>(rabbit.Settings)
        {
            ["ConnectionStrings:EmailServiceDb"] = sql.ConnectionString
        });
        await using var scopeA = _provider.CreateAsyncScope();
        await using var scopeB = providerB.CreateAsyncScope();

        await Task.WhenAll(
            Task.Run(() => DispatchAllAsync(scopeA.ServiceProvider, "instance-a")),
            Task.Run(() => DispatchAllAsync(scopeB.ServiceProvider, "instance-b")));

        var ids = (await DrainQueueAsync()).Select(m => m.BasicProperties.MessageId).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count()); // nenhuma duplicata
        Assert.All(events, e => Assert.Contains(e.Id.ToString(), ids));
    }

    [Fact]
    public async Task BrokerDown_KeepsEventsPending_AndPublishesWhenItReturns()
    {
        var outbox = await InsertEventAsync();
        await rabbit.StopBrokerAsync();
        try
        {
            await using (var scope = _provider.CreateAsyncScope())
                await Dispatcher(scope.ServiceProvider).DispatchBatchAsync();

            var failed = await ReloadAsync(outbox.Id);
            Assert.Null(failed.PublishedAt);
            Assert.True(failed.PublishAttempts >= 1);
            Assert.NotNull(failed.LastError);
            Assert.Null(failed.LockedUntil); // lease liberado para nova tentativa
        }
        finally
        {
            await rabbit.StartBrokerAsync();
        }

        // O mesmo publisher (singleton) precisa se reconectar sozinho.
        var deadline = DateTime.UtcNow.AddSeconds(90);
        OutboxMessage stored;
        do
        {
            await using (var scope = _provider.CreateAsyncScope())
                await Dispatcher(scope.ServiceProvider).DispatchBatchAsync();
            stored = await ReloadAsync(outbox.Id);
            if (stored.PublishedAt is not null) break;
            await Task.Delay(TimeSpan.FromSeconds(2));
        } while (DateTime.UtcNow < deadline);

        Assert.NotNull(stored.PublishedAt);
        Assert.Contains(await DrainQueueAsync(), m => m.BasicProperties.MessageId == outbox.Id.ToString());
    }

    [Fact]
    public async Task UnroutableMessage_FailsInsteadOfBeingSilentlyDropped()
    {
        await using var scope = _provider.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IMessagePublisher>();
        var message = new OutgoingMessage(Guid.NewGuid(), SendEmailMessage.Type, "{}", null);
        await publisher.PublishAsync(message, CancellationToken.None); // abre o canal e declara a topologia

        // Sem a fila, nenhuma rota leva a mensagem a lugar algum.
        await using (var connection = await rabbit.ConnectAsync())
        await using (var channel = await connection.CreateChannelAsync())
            await channel.QueueDeleteAsync(RabbitMqTopology.SendQueue);

        // Com mandatory: true o broker devolve a mensagem e a publicação falha.
        // Sem ele, o broker confirmaria (ack) e descartaria a mensagem em silêncio.
        await Assert.ThrowsAsync<RabbitMQ.Client.Exceptions.PublishReturnException>(
            () => publisher.PublishAsync(message with { MessageId = Guid.NewGuid() }, CancellationToken.None));
    }

    [Fact]
    public async Task Topology_IsDeclaredAsPlanned()
    {
        await using (var scope = _provider.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IMessagePublisher>()
                .PublishAsync(new OutgoingMessage(Guid.NewGuid(), SendEmailMessage.Type, "{}", null), CancellationToken.None);

        // Declarações passivas falham se a entidade não existir.
        await using var connection = await rabbit.ConnectAsync();
        await using var channel = await connection.CreateChannelAsync();
        await channel.ExchangeDeclarePassiveAsync(RabbitMqTopology.Exchange);
        await channel.ExchangeDeclarePassiveAsync(RabbitMqTopology.DeadLetterExchange);
        await channel.QueueDeclarePassiveAsync(RabbitMqTopology.SendQueue);
        await channel.QueueDeclarePassiveAsync(RabbitMqTopology.DeadLetterQueue);

        // Redeclarar só funciona com argumentos idênticos (senão: PRECONDITION_FAILED),
        // então isto prova que as filas existem com exatamente estes argumentos.
        await channel.QueueDeclareAsync("email.send", durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?>
            {
                ["x-queue-type"] = "quorum",
                ["x-dead-letter-exchange"] = "email.dlx",
                ["x-delivery-limit"] = 5
            });
        await channel.QueueDeclareAsync("email.dlq", durable: true, exclusive: false, autoDelete: false,
            arguments: new Dictionary<string, object?> { ["x-queue-type"] = "quorum" });
    }
}
