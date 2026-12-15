namespace EmailService.Application.UseCases.ProcessEmail;

/// <summary>O que fazer quando não se sabe se o provedor aceitou o e-mail.</summary>
public enum AmbiguousResultHandling
{
    /// <summary>Tenta de novo: prefere duplicar a perder (padrão).</summary>
    Retry,

    /// <summary>Marca Failed: prefere não duplicar.</summary>
    Fail
}

/// <summary>Seção de configuração <c>Retry</c>.</summary>
public sealed class RetryOptions
{
    public const string SectionName = "Retry";

    /// <summary>Espera depois da 1ª falha; dobra a cada nova falha.</summary>
    public TimeSpan BaseDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Teto da espera.</summary>
    public TimeSpan MaxDelay { get; init; } = TimeSpan.FromMinutes(30);

    public AmbiguousResultHandling AmbiguousResult { get; init; } = AmbiguousResultHandling.Retry;
}

/// <summary>
/// Backoff exponencial com jitter. O sorteio é injetável para os testes
/// serem determinísticos.
/// </summary>
public sealed class RetryBackoff(RetryOptions options, Func<double>? random = null)
{
    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;

    /// <summary>Resultado ambíguo entra no retry (ver <see cref="RetryOptions.AmbiguousResult"/>).</summary>
    public bool RetriesAmbiguousResults => options.AmbiguousResult == AmbiguousResultHandling.Retry;

    /// <summary>
    /// Espera antes da próxima tentativa, depois da falha da tentativa
    /// <paramref name="failedAttempt"/> (1, 2, 3...): BaseDelay × 2^(n-1),
    /// limitada a MaxDelay, sorteada entre 50% e 100% desse valor.
    /// </summary>
    public TimeSpan DelayAfter(int failedAttempt)
    {
        // Expoente limitado: 2^30 já passa de qualquer teto razoável e evita overflow.
        var exponent = Math.Clamp(failedAttempt - 1, 0, 30);
        var delayMs = Math.Min(options.BaseDelay.TotalMilliseconds * Math.Pow(2, exponent),
            options.MaxDelay.TotalMilliseconds);

        return TimeSpan.FromMilliseconds(delayMs * (0.5 + 0.5 * _random()));
    }

    /// <summary>
    /// Espalha uma espera mínima entre 100% e 150% dela. Usado quando o
    /// provedor pediu para esperar (circuito aberto): antecipar não adianta,
    /// e sem o espalhamento todos voltariam juntos.
    /// </summary>
    public TimeSpan Spread(TimeSpan minimumWait) => minimumWait * (1 + 0.5 * _random());
}
