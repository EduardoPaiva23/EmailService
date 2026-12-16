using System.Text;
using EmailService.Application.Abstractions.Messaging;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.ReprocessDeadLetters;
using EmailService.Domain.Entities;
using EmailService.Infrastructure.Messaging;
using EmailService.Infrastructure.Persistence;
using EmailService.IntegrationTests.Persistence;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;

namespace EmailService.IntegrationTests.Messaging;

/// <summary>
/// Reprocessamento da DLQ contra RabbitMQ e SQL Server reais. As mensagens
/// chegam à DLQ pelo caminho real: publicadas na email.send e rejeitadas sem
/// requeue, como o consumidor faz com uma mensagem que não consegue processar.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class DeadLetterReprocessTests(SqlServerFixture sql, RabbitMqFixture rabbit)
    : IClassFixture<RabbitMqFixture>, IAsyncLifetime
{
    private static readonly DateTime T0 = DateTime.UtcNow;

    private ServiceProvider _provider = null!;
    private IConnection _connection = null!;
    private IChannel _channel = null!;

    public async Task InitializeAsync()
    {
        var settings = new Dictionary<string, string?>(rabbit.Settings)
        {
            ["ConnectionStrings:EmailServiceDb"] = sql.ConnectionString
        };
        _provider = SqlServerFixture.BuildProvider(settings);

        _connection = await rabbit.ConnectAsync();
        _channel = await _connection.CreateChannelAsync();
        await RabbitMqTopology.DeclareAsync(_channel, deliveryLimit: 5, CancellationToken.None);
        await _channel.QueuePurgeAsync(RabbitMqTopology.SendQueue);
        await _channel.QueuePurgeAsync(RabbitMqTopology.DeadLetterQueue);
    }

    public async Task DisposeAsync()
    {
        await _channel.DisposeAsync();
        await _connection.DisposeAsync();
        await _provider.DisposeAsync();
    }

    private async Task<Email> SeedEmailAsync(bool sent = false)
    {
        var client = await sql.CreateClientAsync();
        var email = Email.Create(client.Id, Guid.NewGuid(), "a@example.com", "Assunto", "Corpo", false, 5, T0);
        if (sent)
        {
            email.StartProcessing(T0, T0.AddMinutes(1));
            email.MarkSent(T0, "id");
        }

        await using var scope = sql.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Emails.Add(email);
        await db.SaveChangesAsync();
        return email;
    }

    private static string MessageFor(Guid emailId) => new SendEmailMessage(emailId, Guid.NewGuid(), T0).ToJson();

    /// <summary>Publica na fila principal e rejeita: o broker a envia para a DLQ via email.dlx.</summary>
    private async Task DeadLetterAsync(string body, string messageId)
    {
        var properties = new BasicProperties { MessageId = messageId, Type = SendEmailMessage.Type, Persistent = true };
        await _channel.BasicPublishAsync(RabbitMqTopology.Exchange, RabbitMqTopology.SendRoutingKey,
            mandatory: true, properties, Encoding.UTF8.GetBytes(body));

        var delivery = await WaitForMessageAsync(RabbitMqTopology.SendQueue);
        await _channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false);
    }

    private async Task<BasicGetResult> WaitForMessageAsync(string queue)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (await _channel.BasicGetAsync(queue, autoAck: false) is { } result)
                return result;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Nenhuma mensagem em {queue}.");
    }

    private async Task WaitForCountAsync(string queue, uint expected)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (await _channel.MessageCountAsync(queue) != expected)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"{queue} não chegou a {expected} mensagem(ns).");
            await Task.Delay(50);
        }
    }

    private async Task<DeadLetterReprocessResult> ReprocessAsync(int max = 100)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ReprocessDeadLettersHandler>().HandleAsync(max);
    }

    [Fact]
    public async Task ValidMessagesReturnToMainQueue_ObsoleteAreDropped_InvalidStay()
    {
        var pending = await SeedEmailAsync();
        var sent = await SeedEmailAsync(sent: true);
        await DeadLetterAsync(MessageFor(pending.Id), "msg-pending");
        await DeadLetterAsync(MessageFor(sent.Id), "msg-sent");
        await DeadLetterAsync("{ lixo", "msg-invalida");
        await WaitForCountAsync(RabbitMqTopology.DeadLetterQueue, 3);

        var result = await ReprocessAsync();

        Assert.Equal(new DeadLetterReprocessResult(Requeued: 1, Discarded: 1, Kept: 1), result);

        // A válida voltou para a email.send como mensagem nova: mesmo id e
        // corpo, sem os cabeçalhos de morte (contagem de entregas zerada).
        await WaitForCountAsync(RabbitMqTopology.SendQueue, 1);
        var requeued = await WaitForMessageAsync(RabbitMqTopology.SendQueue);
        Assert.Equal("msg-pending", requeued.BasicProperties.MessageId);
        Assert.Contains(pending.Id.ToString(), Encoding.UTF8.GetString(requeued.Body.Span));
        Assert.False(requeued.BasicProperties.Headers?.ContainsKey("x-death") ?? false);

        // Só a inválida ficou na DLQ, e o motivo original foi preservado.
        await WaitForCountAsync(RabbitMqTopology.DeadLetterQueue, 1);
        await using var scope = _provider.CreateAsyncScope();
        var dlq = scope.ServiceProvider.GetRequiredService<IDeadLetterQueue>();
        var kept = await dlq.ReceiveAsync(CancellationToken.None);
        Assert.Equal("msg-invalida", kept!.MessageId);
        Assert.Equal("rejected", kept.Reason);
    }

    [Fact]
    public async Task MaxLimitsTheRun_AndUnreadMessagesStayInTheDlq()
    {
        var pending = await SeedEmailAsync();
        for (var i = 0; i < 3; i++)
            await DeadLetterAsync(MessageFor(pending.Id), $"msg-{i}");
        await WaitForCountAsync(RabbitMqTopology.DeadLetterQueue, 3);

        var result = await ReprocessAsync(max: 2);

        Assert.Equal(2, result.Requeued);
        await WaitForCountAsync(RabbitMqTopology.SendQueue, 2);
        await WaitForCountAsync(RabbitMqTopology.DeadLetterQueue, 1);
    }

    [Fact]
    public async Task MessagesWithoutAction_ReturnToTheDlq_WhenTheSessionEnds()
    {
        await DeadLetterAsync("{ lixo", "msg-em-voo");
        await WaitForCountAsync(RabbitMqTopology.DeadLetterQueue, 1);

        // Simula o processo morrendo depois de ler, antes de decidir.
        await using (var scope = _provider.CreateAsyncScope())
        {
            var dlq = scope.ServiceProvider.GetRequiredService<IDeadLetterQueue>();
            Assert.NotNull(await dlq.ReceiveAsync(CancellationToken.None));
        }

        await WaitForCountAsync(RabbitMqTopology.DeadLetterQueue, 1);
    }
}
