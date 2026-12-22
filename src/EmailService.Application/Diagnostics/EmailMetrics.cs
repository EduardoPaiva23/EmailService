using System.Diagnostics.Metrics;
using EmailService.Application.Abstractions.EmailSending;
using EmailService.Domain.Enums;

namespace EmailService.Application.Diagnostics;

/// <summary>Fotografia do backlog, atualizada periodicamente pelo Worker.</summary>
/// <param name="SendQueueDepth">Mensagens prontas em email.send.</param>
/// <param name="DeadLetterQueueDepth">Mensagens em email.dlq.</param>
/// <param name="OutboxPending">Eventos da Outbox já disponíveis e ainda não publicados.</param>
/// <param name="OutboxOldestAge">Há quanto tempo o evento disponível mais antigo espera publicação.</param>
public sealed record BacklogSnapshot(
    long SendQueueDepth, long DeadLetterQueueDepth, long OutboxPending, TimeSpan OutboxOldestAge);

/// <summary>
/// Métricas de negócio e de fila (System.Diagnostics.Metrics). Como no
/// <see cref="EmailServiceDiagnostics"/>, só a biblioteca padrão: o host
/// decide se e para onde exportar, com <c>AddMeter(MeterName)</c>.
/// <para>
/// Os nomes seguem o padrão do OpenTelemetry (minúsculas, separados por
/// ponto) e as unidades seguem UCUM ("s" para segundos, "{email}" para
/// contagens anotadas).
/// </para>
/// </summary>
public sealed class EmailMetrics
{
    public const string MeterName = "EmailService";

    private readonly Meter _meter;
    private readonly Counter<long> _accepted;
    private readonly Counter<long> _sendAttempts;
    private readonly Histogram<double> _sendDuration;
    private readonly Counter<long> _completed;
    private readonly Histogram<int> _attemptsPerEmail;
    private readonly Counter<long> _retries;
    private readonly Counter<long> _postponed;
    private readonly Histogram<double> _queueWait;

    private BacklogSnapshot? _backlog;
    private int _backlogGaugesCreated;

    public EmailMetrics(IMeterFactory meterFactory)
    {
        // Meter criado pela fábrica do DI: cada container tem o seu, e os
        // testes conseguem observar só as medições do próprio provider.
        _meter = meterFactory.Create(MeterName);

        _accepted = _meter.CreateCounter<long>("emailservice.emails.accepted", "{email}",
            "E-mails aceitos pela API (repetições por Idempotency-Key não contam).");
        _sendAttempts = _meter.CreateCounter<long>("emailservice.send.attempts", "{attempt}",
            "Tentativas de envio ao provedor, por resultado (success, transient_error, permanent_error, ambiguous, abandoned).");
        _sendDuration = _meter.CreateHistogram<double>("emailservice.send.duration", "s",
            "Duração de cada tentativa de envio ao provedor.");
        _completed = _meter.CreateCounter<long>("emailservice.emails.completed", "{email}",
            "E-mails que chegaram a um estado final de envio (sent ou failed).");
        _attemptsPerEmail = _meter.CreateHistogram<int>("emailservice.email.attempts", "{attempt}",
            "Tentativas usadas por e-mail ao chegar a um estado final.");
        _retries = _meter.CreateCounter<long>("emailservice.emails.retries", "{email}",
            "Retries automáticos agendados (erro temporário ou ambíguo).");
        _postponed = _meter.CreateCounter<long>("emailservice.emails.postponed", "{email}",
            "Envios adiados sem tentativa porque o circuito estava aberto.");
        _queueWait = _meter.CreateHistogram<double>("emailservice.queue.wait", "s",
            "Tempo entre a publicação na email.send e a entrega ao consumidor.");
    }

    public void EmailAccepted() => _accepted.Add(1);

    public void SendAttempted(EmailSendStatus status, TimeSpan duration)
    {
        var outcome = new KeyValuePair<string, object?>("outcome", OutcomeTag(status));
        _sendAttempts.Add(1, outcome);
        _sendDuration.Record(duration.TotalSeconds, outcome);
    }

    /// <summary>
    /// Tentativa sem resultado (o Worker caiu no meio). Conta em send.attempts
    /// com outcome "abandoned", mas não em send.duration: o tempo até a
    /// recuperação é o do lease, não o do envio, e distorceria o histograma.
    /// </summary>
    public void SendAbandoned() =>
        _sendAttempts.Add(1, new KeyValuePair<string, object?>("outcome", "abandoned"));

    /// <summary>Chamado ao gravar Sent ou Failed.</summary>
    public void EmailCompleted(EmailStatus status, int attempts)
    {
        var tag = new KeyValuePair<string, object?>("status", status == EmailStatus.Sent ? "sent" : "failed");
        _completed.Add(1, tag);
        _attemptsPerEmail.Record(attempts, tag);
    }

    public void RetryScheduled() => _retries.Add(1);

    public void Postponed() => _postponed.Add(1);

    public void QueueWait(TimeSpan wait) => _queueWait.Record(Math.Max(0, wait.TotalSeconds));

    /// <summary>
    /// Atualiza os gauges de backlog. Os gauges só são criados na primeira
    /// chamada, para que a API (que nunca chama) não publique zeros falsos.
    /// </summary>
    public void UpdateBacklog(BacklogSnapshot snapshot)
    {
        Volatile.Write(ref _backlog, snapshot);
        if (Interlocked.Exchange(ref _backlogGaugesCreated, 1) == 1)
            return;

        // Observable: o valor é lido no momento da coleta (a cada exportação),
        // não a cada mudança. Por isso guardamos a última fotografia.
        _meter.CreateObservableGauge("emailservice.queue.depth", () =>
        {
            var b = Volatile.Read(ref _backlog)!;
            return new[]
            {
                new Measurement<long>(b.SendQueueDepth, new KeyValuePair<string, object?>("queue", "email.send")),
                new Measurement<long>(b.DeadLetterQueueDepth, new KeyValuePair<string, object?>("queue", "email.dlq"))
            };
        }, "{message}", "Mensagens prontas em cada fila.");

        _meter.CreateObservableGauge("emailservice.outbox.pending",
            () => Volatile.Read(ref _backlog)!.OutboxPending, "{event}",
            "Eventos da Outbox disponíveis e ainda não publicados.");

        _meter.CreateObservableGauge("emailservice.outbox.oldest_age",
            () => Volatile.Read(ref _backlog)!.OutboxOldestAge.TotalSeconds, "s",
            "Idade do evento disponível mais antigo ainda não publicado.");
    }

    private static string OutcomeTag(EmailSendStatus status) => status switch
    {
        EmailSendStatus.Success => "success",
        EmailSendStatus.TransientError => "transient_error",
        EmailSendStatus.PermanentError => "permanent_error",
        _ => "ambiguous"
    };
}
