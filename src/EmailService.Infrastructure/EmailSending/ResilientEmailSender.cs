using System.Threading.RateLimiting;
using EmailService.Application.Abstractions.EmailSending;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.CircuitBreaker;

namespace EmailService.Infrastructure.EmailSending;

/// <summary>Seção de configuração <c>EmailSendingResilience</c>.</summary>
public sealed class EmailSendingResilienceOptions
{
    public const string SectionName = "EmailSendingResilience";

    /// <summary>Proporção de falhas do provedor (temporárias ou ambíguas) que abre o circuito.</summary>
    public double FailureRatio { get; init; } = 0.5;

    /// <summary>Envios mínimos na janela antes de avaliar a proporção (evita abrir com 1 falha em 1 envio).</summary>
    public int MinimumThroughput { get; init; } = 10;

    /// <summary>Janela em que a proporção de falhas é medida.</summary>
    public TimeSpan SamplingDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Tempo com o circuito aberto antes de deixar passar um envio de teste.</summary>
    public TimeSpan BreakDuration { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Limite de envios por segundo desta instância (0 = sem limite). Ajustar ao plano do provedor.</summary>
    public int MaxSendsPerSecond { get; init; } = 50;

    /// <summary>Envios que podem esperar por vaga no limite antes de serem recusados.</summary>
    public int RateLimitQueueLimit { get; init; } = 100;
}

/// <summary>
/// Decorador do sender real: limite de taxa e circuit breaker (Polly).
/// Também responde ao handler se vale tentar agora (<see cref="IEmailSenderAvailability"/>):
/// com o circuito aberto, o e-mail é adiado sem consumir tentativa.
/// </summary>
public sealed class ResilientEmailSender : IEmailSender, IEmailSenderAvailability, IDisposable
{
    /// <summary>Chave de DI do sender real (SMTP ou simulado) que este decorador envolve.</summary>
    public const string InnerSenderKey = "EmailSending:Provider";

    private readonly IEmailSender _inner;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ResilientEmailSender> _logger;
    private readonly ResiliencePipeline<EmailSendResult> _pipeline;
    private readonly RateLimiter? _rateLimiter;

    // Até quando o circuito fica aberto. Guardado à parte porque o Polly só
    // passa para meio aberto na próxima chamada, e com o circuito aberto o
    // handler nem chama: sem este prazo, o circuito nunca reabriria.
    private long _blockedUntilTicks;

    public ResilientEmailSender(
        [FromKeyedServices(InnerSenderKey)] IEmailSender inner,
        EmailSendingResilienceOptions options,
        TimeProvider timeProvider,
        ILogger<ResilientEmailSender> logger)
    {
        _inner = inner;
        _timeProvider = timeProvider;
        _logger = logger;

        _pipeline = new ResiliencePipelineBuilder<EmailSendResult> { TimeProvider = timeProvider }
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions<EmailSendResult>
            {
                // Conta como falha só o que indica problema no provedor. Erro
                // permanente (ex.: 550, destinatário inexistente) é culpa do e-mail.
                ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Result?.Status is EmailSendStatus.TransientError or EmailSendStatus.Ambiguous),
                FailureRatio = options.FailureRatio,
                MinimumThroughput = options.MinimumThroughput,
                SamplingDuration = options.SamplingDuration,
                BreakDuration = options.BreakDuration,
                OnOpened = args =>
                {
                    Interlocked.Exchange(ref _blockedUntilTicks, (_timeProvider.GetUtcNow() + args.BreakDuration).UtcTicks);
                    _logger.LogWarning("Circuito do provedor de e-mail ABERTO por {BreakDuration}: envios adiados.",
                        args.BreakDuration);
                    return ValueTask.CompletedTask;
                },
                OnHalfOpened = _ =>
                {
                    _logger.LogInformation("Circuito do provedor de e-mail MEIO ABERTO: testando com um envio.");
                    return ValueTask.CompletedTask;
                },
                OnClosed = _ =>
                {
                    Interlocked.Exchange(ref _blockedUntilTicks, 0);
                    _logger.LogInformation("Circuito do provedor de e-mail FECHADO: envios normalizados.");
                    return ValueTask.CompletedTask;
                }
            })
            .Build();

        if (options.MaxSendsPerSecond > 0)
        {
            // Token bucket: até N envios por segundo, com fila para quem chegar acima disso.
            _rateLimiter = new TokenBucketRateLimiter(new TokenBucketRateLimiterOptions
            {
                TokenLimit = options.MaxSendsPerSecond,
                TokensPerPeriod = options.MaxSendsPerSecond,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                QueueLimit = options.RateLimitQueueLimit,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                AutoReplenishment = true
            });
        }
    }

    public TimeSpan? RetryAfter
    {
        get
        {
            var blockedUntil = Interlocked.Read(ref _blockedUntilTicks);
            if (blockedUntil == 0)
                return null;
            var remaining = new DateTimeOffset(blockedUntil, TimeSpan.Zero) - _timeProvider.GetUtcNow();
            return remaining > TimeSpan.Zero ? remaining : null; // vencido: libera o envio de teste
        }
    }

    public async Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        // O limite fica fora do circuito: recusa local não é falha do provedor.
        using var lease = _rateLimiter is null ? null : await _rateLimiter.AcquireAsync(1, cancellationToken);
        if (lease is { IsAcquired: false })
            return new EmailSendResult(EmailSendStatus.TransientError,
                Error: "Limite local de envios por segundo excedido; envio não tentado.");

        try
        {
            return await _pipeline.ExecuteAsync(
                static async (state, ct) => await state.Inner.SendAsync(state.Message, ct),
                (Inner: _inner, Message: message),
                cancellationToken);
        }
        catch (BrokenCircuitException)
        {
            // O circuito abriu entre a consulta do handler e o envio (ou outro
            // envio de teste já está em andamento): o provedor não foi chamado.
            return new EmailSendResult(EmailSendStatus.TransientError,
                Error: "Circuito aberto: provedor indisponível; envio não tentado.");
        }
    }

    public void Dispose() => _rateLimiter?.Dispose();
}
