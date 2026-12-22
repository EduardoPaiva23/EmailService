using System.Diagnostics.Metrics;
using EmailService.Application.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace EmailService.UnitTests.Application;

/// <summary>
/// <see cref="EmailMetrics"/> com uma IMeterFactory própria. Cada instância
/// tem o seu Meter, então os coletores de um teste não enxergam as medições
/// de outro, mesmo com os testes rodando em paralelo.
/// </summary>
internal sealed class TestMetrics : IDisposable
{
    private readonly ServiceProvider _provider = new ServiceCollection().AddMetrics().BuildServiceProvider();

    public TestMetrics() => Metrics = new EmailMetrics(_provider.GetRequiredService<IMeterFactory>());

    public EmailMetrics Metrics { get; }

    /// <summary>Coleta as medições de um instrumento do Meter desta instância.</summary>
    public MetricCollector<T> Collect<T>(string instrumentName) where T : struct =>
        new(_provider.GetRequiredService<IMeterFactory>(), EmailMetrics.MeterName, instrumentName);

    public void Dispose() => _provider.Dispose();
}
