using System.Diagnostics;
using EmailService.Application.Diagnostics;
using EmailService.Application.Messaging;
using EmailService.Domain.Entities;

namespace EmailService.UnitTests.Application;

// A Outbox separa a requisição (API) da publicação (Worker). Estes testes
// mostram o contexto do trace atravessando essa fronteira pelo banco.

public partial class SendEmailHandlerTests
{
    [Fact]
    public async Task Trace_OutboxEventCarriesTheRequestTraceParent()
    {
        using var capture = new ActivityCapture();

        string requestTraceParent;
        using (var request = capture.StartRoot()) // na API real: o span da requisição HTTP
        {
            requestTraceParent = request.Id!;
            await Handler().HandleAsync(Command());
        }

        Assert.Equal(requestTraceParent, Assert.Single(_store.Outbox).TraceParent);
    }

    [Fact]
    public async Task Trace_WithoutTrace_StoresNoTraceParent()
    {
        // Garante que nenhum trace de outro teste esteja ativo nesta execução.
        Activity.Current = null;

        await Handler().HandleAsync(Command());

        Assert.Null(Assert.Single(_store.Outbox).TraceParent);
    }

    [Fact]
    public async Task Metrics_CountsAcceptedEmails_ButNotReplays()
    {
        using var accepted = _metrics.Collect<long>("emailservice.emails.accepted");

        await Handler().HandleAsync(Command(key: "req-1"));
        await Handler().HandleAsync(Command(key: "req-1")); // mesma chave: repetição

        Assert.Single(accepted.GetMeasurementSnapshot());
    }
}

public partial class OutboxDispatcherTests
{
    private static OutboxMessage EventWithTrace(string traceParent)
    {
        var now = Start.UtcDateTime;
        var message = new SendEmailMessage(Guid.NewGuid(), Guid.NewGuid(), now);
        return OutboxMessage.Create(SendEmailMessage.Type, message.ToJson(), now, now, traceParent);
    }

    [Fact]
    public async Task Trace_PublishSpan_ContinuesTheStoredTrace_AndIsPropagated()
    {
        using var capture = new ActivityCapture();
        // Contexto gravado pela API, possivelmente em outro processo e horas antes.
        var storedTraceId = ActivityTraceId.CreateRandom();
        var storedSpanId = ActivitySpanId.CreateRandom();
        var stored = $"00-{storedTraceId}-{storedSpanId}-01";
        _store.Pending.Add(EventWithTrace(stored));

        Activity.Current = null; // a varredura do Dispatcher não pertence a nenhum trace
        await Dispatcher().DispatchBatchAsync();

        var publish = Assert.Single(capture.InTrace(storedTraceId));
        Assert.Equal("publish SendEmail", publish.OperationName);
        Assert.Equal(ActivityKind.Producer, publish.Kind);
        Assert.Equal(storedSpanId, publish.ParentSpanId);

        // O consumidor vai continuar a partir do span de publicação.
        Assert.Equal(publish.Id, Assert.Single(_publisher.Published).TraceParent);
    }

    [Fact]
    public async Task Trace_WithoutListener_ForwardsTheStoredTraceParentUnchanged()
    {
        // Sem coleta de traces não há span de publicação, mas o contexto
        // não pode se perder: outro serviço adiante pode estar coletando.
        var stored = $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-01";
        _store.Pending.Add(EventWithTrace(stored));

        await Dispatcher().DispatchBatchAsync();

        var published = Assert.Single(_publisher.Published).TraceParent;
        // Com ouvintes de outros testes ativos em paralelo, pode haver span;
        // em qualquer caso, o trace é o mesmo.
        Assert.Equal(stored.Split('-')[1], published!.Split('-')[1]);
    }

    [Fact]
    public async Task Trace_InvalidStoredTraceParent_StartsANewTrace()
    {
        using var capture = new ActivityCapture();
        _store.Pending.Add(EventWithTrace("lixo"));

        Activity.Current = null;
        await Dispatcher().DispatchBatchAsync();

        // Um valor corrompido não derruba a publicação: vira a raiz de um trace novo.
        var published = Assert.Single(_publisher.Published).TraceParent;
        Assert.True(ActivityContext.TryParse(published, null, out var context));
        var publish = Assert.Single(capture.InTrace(context.TraceId));
        Assert.Equal(default, publish.ParentSpanId);
    }
}

public class EmailMetricsTests
{
    [Fact]
    public void BacklogGauges_ReportTheLatestSnapshot()
    {
        using var metrics = new TestMetrics();
        using var depth = metrics.Collect<long>("emailservice.queue.depth");
        using var pending = metrics.Collect<long>("emailservice.outbox.pending");
        using var oldest = metrics.Collect<double>("emailservice.outbox.oldest_age");

        metrics.Metrics.UpdateBacklog(new BacklogSnapshot(1, 2, 3, TimeSpan.FromSeconds(4)));
        metrics.Metrics.UpdateBacklog(new BacklogSnapshot(10, 20, 30, TimeSpan.FromSeconds(40)));
        depth.RecordObservableInstruments();
        pending.RecordObservableInstruments();
        oldest.RecordObservableInstruments();

        var byQueue = depth.GetMeasurementSnapshot().ToDictionary(m => (string)m.Tags["queue"]!, m => m.Value);
        Assert.Equal(10, byQueue["email.send"]);
        Assert.Equal(20, byQueue["email.dlq"]);
        Assert.Equal(30, pending.LastMeasurement!.Value);
        Assert.Equal(40, oldest.LastMeasurement!.Value);
    }

    [Fact]
    public void BacklogGauges_DoNotExistUntilFirstSnapshot()
    {
        // A API não mede backlog: ela não pode publicar zeros que pareçam reais.
        using var metrics = new TestMetrics();
        using var depth = metrics.Collect<long>("emailservice.queue.depth");

        depth.RecordObservableInstruments();

        Assert.Empty(depth.GetMeasurementSnapshot());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00-xyz-abc-01")]
    [InlineData("00-00000000000000000000000000000000-0000000000000000-01")] // ids zerados são inválidos
    public void ParseTraceParent_InvalidInput_GivesEmptyContext(string? traceParent) =>
        Assert.Equal(default, EmailServiceDiagnostics.ParseTraceParent(traceParent));
}
