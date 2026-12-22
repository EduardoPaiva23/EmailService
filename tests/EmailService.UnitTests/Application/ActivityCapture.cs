using System.Collections.Concurrent;
using System.Diagnostics;
using EmailService.Application.Diagnostics;

namespace EmailService.UnitTests.Application;

/// <summary>
/// Faz o papel do SDK do OpenTelemetry nos testes: ouve a fonte do serviço
/// (sem ouvinte, StartActivity devolve null e nada é rastreado) e guarda os
/// spans terminados.
/// <para>
/// Ouvintes são globais ao processo e os testes rodam em paralelo; por isso
/// cada teste abre o próprio trace com <see cref="StartRoot"/> e lê só os
/// spans desse trace em <see cref="InTrace"/>.
/// </para>
/// </summary>
internal sealed class ActivityCapture : IDisposable
{
    private static readonly ActivitySource TestSource = new("EmailService.Tests");

    private readonly ConcurrentQueue<Activity> _stopped = new();
    private readonly ActivityListener _listener;

    public ActivityCapture()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is EmailServiceDiagnostics.SourceName or "EmailService.Tests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => _stopped.Enqueue(activity)
        };
        ActivitySource.AddActivityListener(_listener);
    }

    /// <summary>Simula a requisição HTTP que inicia o trace (na API real, é a instrumentação do ASP.NET Core).</summary>
    public Activity StartRoot() => TestSource.StartActivity("teste")!;

    public IReadOnlyList<Activity> InTrace(ActivityTraceId traceId) =>
        _stopped.Where(a => a.TraceId == traceId && a.Source.Name == EmailServiceDiagnostics.SourceName).ToList();

    public void Dispose() => _listener.Dispose();
}
