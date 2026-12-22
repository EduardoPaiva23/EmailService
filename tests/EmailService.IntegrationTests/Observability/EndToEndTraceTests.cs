using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using EmailService.Application.Diagnostics;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.SendEmail;
using EmailService.Domain.Enums;
using EmailService.Infrastructure.Messaging;
using EmailService.Infrastructure.Persistence;
using EmailService.IntegrationTests.Messaging;
using EmailService.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace EmailService.IntegrationTests.Observability;

/// <summary>
/// Um trace por e-mail, atravessando as duas fronteiras assíncronas:
/// requisição → (Outbox, banco) → publicação → (RabbitMQ) → processamento → envio.
/// SQL Server e RabbitMQ reais; o envio usa o sender fake.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class EndToEndTraceTests(SqlServerFixture sql, RabbitMqFixture rabbit)
    : IClassFixture<RabbitMqFixture>, IAsyncLifetime
{
    private const string TestSourceName = "EmailService.IntegrationTests";
    private static readonly ActivitySource TestSource = new(TestSourceName);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private readonly ConcurrentQueue<Activity> _spans = new();
    private ActivityListener _listener = null!;
    private ServiceProvider _provider = null!;
    private RabbitMqEmailConsumer _consumer = null!;

    public async Task InitializeAsync()
    {
        // Faz o papel do SDK do OpenTelemetry: sem ouvinte, nenhum span é criado.
        _listener = new ActivityListener
        {
            // Por nome, não por instância: comparar com o campo estático o inicializaria
            // dentro deste callback, e a fonte criada ali não seria associada ao ouvinte.
            ShouldListenTo = s => s.Name is EmailServiceDiagnostics.SourceName or TestSourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _spans.Enqueue
        };
        ActivitySource.AddActivityListener(_listener);

        var settings = new Dictionary<string, string?>(rabbit.Settings)
        {
            ["ConnectionStrings:EmailServiceDb"] = sql.ConnectionString,
            ["EmailSending:Provider"] = "Fake",
            ["FakeEmailSender:Delay"] = "00:00:00.050"
        };
        _provider = SqlServerFixture.BuildProvider(settings);

        await using (var connection = await rabbit.ConnectAsync())
        await using (var channel = await connection.CreateChannelAsync())
        {
            await RabbitMqTopology.DeclareAsync(channel, deliveryLimit: 5, CancellationToken.None);
            await channel.QueuePurgeAsync(RabbitMqTopology.SendQueue);
        }

        _consumer = _provider.GetRequiredService<RabbitMqEmailConsumer>();
        await _consumer.StartAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        await _consumer.StopAsync(CancellationToken.None);
        await _provider.DisposeAsync();
        _listener.Dispose();
    }

    [Fact]
    public async Task OneTrace_FromRequestToSmtp_AcrossOutboxAndQueue()
    {
        var client = await sql.CreateClientAsync();
        using var queueWait = new MetricCollector<double>(
            _provider.GetRequiredService<IMeterFactory>(), EmailMetrics.MeterName, "emailservice.queue.wait");

        // 1. "Requisição da API": o handler roda dentro do span raiz.
        ActivityTraceId traceId;
        Guid emailId;
        using (var request = TestSource.StartActivity("POST /api/v1/emails")!)
        {
            traceId = request.TraceId;
            await using var scope = _provider.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<SendEmailHandler>().HandleAsync(
                new SendEmailCommand(client.Id, "trace-1", Guid.NewGuid(), "cliente@example.com",
                    "Trace", "<p>oi</p>", true));
            emailId = result.Id;
        }

        // 2. "Dispatcher": outro momento, fora de qualquer trace (como no Worker).
        Activity.Current = null;
        await PublishUntilAsync(emailId);

        // 3. Consumidor (já rodando) processa e envia.
        await WaitUntilAsync(async () => (await StatusAsync(emailId)) == EmailStatus.Sent);
        await WaitUntilAsync(() => Task.FromResult(SpansIn(traceId).Any(s => s.Kind == ActivityKind.Consumer)));

        var spans = SpansIn(traceId);
        var publish = Assert.Single(spans, s => s.OperationName == "publish SendEmail");
        var process = Assert.Single(spans, s => s.OperationName == "process email.send");
        var send = Assert.Single(spans, s => s.OperationName == "send email");

        // A cadeia de pais: requisição → publish → process → send.
        Assert.Equal(ActivityKind.Producer, publish.Kind);
        Assert.Equal(publish.SpanId, process.ParentSpanId);   // atravessou o RabbitMQ
        Assert.Equal(ActivityKind.Consumer, process.Kind);
        Assert.Equal(process.SpanId, send.ParentSpanId);
        Assert.Equal(emailId, process.GetTagItem(EmailServiceDiagnostics.Tags.EmailId));
        Assert.Equal("Sent", process.GetTagItem(EmailServiceDiagnostics.Tags.Outcome));

        // A espera na fila foi medida na entrega.
        Assert.Contains(queueWait.GetMeasurementSnapshot(), m => m.Value >= 0);
    }

    private IReadOnlyList<Activity> SpansIn(ActivityTraceId traceId) =>
        _spans.Where(s => s.TraceId == traceId && s.Source.Name == EmailServiceDiagnostics.SourceName).ToList();

    /// <summary>O banco é compartilhado: varre até o evento deste e-mail sair.</summary>
    private async Task PublishUntilAsync(Guid emailId)
    {
        await WaitUntilAsync(async () =>
        {
            await using var scope = _provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OutboxDispatcher>().DispatchBatchAsync();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            return await db.OutboxMessages.AnyAsync(o =>
                o.Payload.Contains(emailId.ToString()) && o.PublishedAt != null && o.TraceParent != null);
        });
    }

    private async Task<EmailStatus> StatusAsync(Guid emailId)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Emails
            .Where(e => e.Id == emailId).Select(e => e.Status).SingleAsync();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("Condição não atingida a tempo.");
            await Task.Delay(100);
        }
    }
}
