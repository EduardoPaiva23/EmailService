using System.Diagnostics;
using EmailService.Application.Abstractions.EmailSending;
using EmailService.Application.Diagnostics;
using EmailService.Application.Exceptions;
using EmailService.Application.UseCases.ProcessEmail;

namespace EmailService.UnitTests.Application;

// Métricas e traces do ProcessEmailHandler. Mesma classe (partial) dos
// demais testes do handler, para reaproveitar os dublês e o Handler().
public partial class ProcessEmailHandlerTests
{
    // ---------- métricas ----------

    [Fact]
    public async Task Metrics_Sent_CountsAttemptDurationAndCompletion()
    {
        var email = SeedPending();
        _sender.OnSend = () => _clock.Advance(TimeSpan.FromMilliseconds(250));
        using var attempts = _metrics.Collect<long>("emailservice.send.attempts");
        using var duration = _metrics.Collect<double>("emailservice.send.duration");
        using var completed = _metrics.Collect<long>("emailservice.emails.completed");
        using var perEmail = _metrics.Collect<int>("emailservice.email.attempts");

        await Handler().HandleAsync(email.Id);

        var attempt = Assert.Single(attempts.GetMeasurementSnapshot());
        Assert.Equal("success", attempt.Tags["outcome"]);
        Assert.Equal(0.25, Assert.Single(duration.GetMeasurementSnapshot()).Value, precision: 3);
        Assert.Equal("sent", Assert.Single(completed.GetMeasurementSnapshot()).Tags["status"]);
        Assert.Equal(1, Assert.Single(perEmail.GetMeasurementSnapshot()).Value);
    }

    [Fact]
    public async Task Metrics_TransientWithAttemptsLeft_CountsRetry_NotCompletion()
    {
        var email = SeedPending();
        _sender.Next = Failure(EmailSendStatus.TransientError);
        using var attempts = _metrics.Collect<long>("emailservice.send.attempts");
        using var retries = _metrics.Collect<long>("emailservice.emails.retries");
        using var completed = _metrics.Collect<long>("emailservice.emails.completed");

        await Handler().HandleAsync(email.Id);

        Assert.Equal("transient_error", Assert.Single(attempts.GetMeasurementSnapshot()).Tags["outcome"]);
        Assert.Single(retries.GetMeasurementSnapshot());
        Assert.Empty(completed.GetMeasurementSnapshot());
    }

    [Fact]
    public async Task Metrics_LastAttemptFails_CompletesAsFailed_WithAttemptsUsed()
    {
        var email = SeedPending(maxAttempts: 1);
        _sender.Next = Failure(EmailSendStatus.TransientError);
        using var completed = _metrics.Collect<long>("emailservice.emails.completed");
        using var perEmail = _metrics.Collect<int>("emailservice.email.attempts");

        await Handler().HandleAsync(email.Id);

        Assert.Equal("failed", Assert.Single(completed.GetMeasurementSnapshot()).Tags["status"]);
        Assert.Equal(1, Assert.Single(perEmail.GetMeasurementSnapshot()).Value);
    }

    [Fact]
    public async Task Metrics_Postponed_CountsPostpone_AndNoAttempt()
    {
        var email = SeedPending();
        _availability.RetryAfter = TimeSpan.FromSeconds(30);
        using var postponed = _metrics.Collect<long>("emailservice.emails.postponed");
        using var attempts = _metrics.Collect<long>("emailservice.send.attempts");

        await Handler().HandleAsync(email.Id);

        Assert.Single(postponed.GetMeasurementSnapshot());
        Assert.Empty(attempts.GetMeasurementSnapshot());
    }

    [Fact]
    public async Task Metrics_LeaseLostOnFinalSave_RecordsNothing()
    {
        // O resultado não foi gravado (outra instância assumiu): medir aqui
        // contaria o e-mail duas vezes, porque a recuperação também mede.
        var email = SeedPending();
        _sender.OnSend = () =>
            _store.ThrowOnNextSave = new ConcurrencyConflictException("recuperado", new Exception());
        using var attempts = _metrics.Collect<long>("emailservice.send.attempts");
        using var completed = _metrics.Collect<long>("emailservice.emails.completed");

        Assert.Equal(ProcessEmailOutcome.Skipped, await Handler().HandleAsync(email.Id));
        Assert.Empty(attempts.GetMeasurementSnapshot());
        Assert.Empty(completed.GetMeasurementSnapshot());
    }

    // ---------- traces ----------

    [Fact]
    public async Task Trace_SendSpan_IsChildOfCurrentSpan_WithOutcome()
    {
        using var capture = new ActivityCapture();
        var email = SeedPending();

        ActivityTraceId traceId;
        ActivitySpanId rootSpanId;
        using (var root = capture.StartRoot()) // no Worker real, é o span "process email.send"
        {
            (traceId, rootSpanId) = (root.TraceId, root.SpanId);
            await Handler().HandleAsync(email.Id);
        }

        var send = Assert.Single(capture.InTrace(traceId), a => a.OperationName == "send email");
        Assert.Equal(rootSpanId, send.ParentSpanId);
        Assert.Equal(ActivityStatusCode.Unset, send.Status);
        Assert.Equal("Success", send.GetTagItem(EmailServiceDiagnostics.Tags.Outcome));
        Assert.Equal(1, send.GetTagItem("emailservice.attempt"));
    }

    [Fact]
    public async Task Trace_FailedSend_MarksSpanAsError()
    {
        using var capture = new ActivityCapture();
        var email = SeedPending();
        _sender.Next = Failure(EmailSendStatus.PermanentError);

        ActivityTraceId traceId;
        using (var root = capture.StartRoot())
        {
            traceId = root.TraceId;
            await Handler().HandleAsync(email.Id);
        }

        var send = Assert.Single(capture.InTrace(traceId), a => a.OperationName == "send email");
        Assert.Equal(ActivityKind.Client, send.Kind);
        Assert.Equal(ActivityStatusCode.Error, send.Status);
        Assert.Equal("PermanentError", send.GetTagItem(EmailServiceDiagnostics.Tags.Outcome));
        Assert.Equal(email.Id, send.GetTagItem(EmailServiceDiagnostics.Tags.EmailId));
    }
}
