using System.Collections.Concurrent;
using EmailService.Application.Abstractions.EmailSending;
using EmailService.Application.Messaging;
using EmailService.Application.UseCases.ProcessEmail;
using EmailService.Application.UseCases.RecoverAbandonedEmails;
using EmailService.Domain.Entities;
using EmailService.Domain.Enums;
using EmailService.Infrastructure.EmailSending;
using EmailService.Infrastructure.Messaging;
using EmailService.Infrastructure.Persistence;
using EmailService.IntegrationTests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EmailService.IntegrationTests.Messaging;

/// <summary>
/// Cenários de falha da Etapa 7 com o pipeline inteiro rodando: Outbox
/// Dispatcher, RabbitMQ, consumidor e SQL Server reais. Só o provedor de
/// e-mail é simulado, para o teste decidir quando ele falha.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class ResilienceScenarioTests(SqlServerFixture sql, RabbitMqFixture rabbit)
    : IClassFixture<RabbitMqFixture>, IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(40);

    private readonly ControllableSender _provider = new();
    private readonly CancellationTokenSource _stop = new();
    private ServiceProvider _services = null!;
    private RabbitMqEmailConsumer _consumer = null!;
    private Task _dispatcherLoop = Task.CompletedTask;

    public async Task InitializeAsync()
    {
        var settings = new Dictionary<string, string?>(rabbit.Settings)
        {
            ["ConnectionStrings:EmailServiceDb"] = sql.ConnectionString,
            ["RabbitMq:ConsumerConcurrency"] = "4",
            ["RabbitMq:RequeueDelay"] = "00:00:00.200"
        };
        _services = SqlServerFixture.BuildProvider(settings, services =>
        {
            // Registrados depois de AddApplication/AddInfrastructure: o último vence.
            services.AddKeyedSingleton<IEmailSender>(ResilientEmailSender.InnerSenderKey, _provider);
            services.AddSingleton(new RetryOptions
            {
                BaseDelay = TimeSpan.FromMilliseconds(200),
                MaxDelay = TimeSpan.FromSeconds(1)
            });
            services.AddSingleton(new EmailSendingResilienceOptions
            {
                FailureRatio = 0.5,
                MinimumThroughput = 3,
                SamplingDuration = TimeSpan.FromSeconds(10),
                BreakDuration = TimeSpan.FromSeconds(2),
                MaxSendsPerSecond = 0
            });
        });

        await using (var connection = await rabbit.ConnectAsync())
        await using (var channel = await connection.CreateChannelAsync())
        {
            await RabbitMqTopology.DeclareAsync(channel, deliveryLimit: 5, CancellationToken.None);
            await channel.QueuePurgeAsync(RabbitMqTopology.SendQueue);
        }

        // Eventos pendentes deixados por outros testes não entram neste cenário.
        await using (var scope = _services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().OutboxMessages
                .Where(o => o.PublishedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(o => o.PublishedAt, DateTime.UtcNow));

        _consumer = _services.GetRequiredService<RabbitMqEmailConsumer>();
        await _consumer.StartAsync(CancellationToken.None);
        _dispatcherLoop = RunDispatcherAsync(_stop.Token);
    }

    public async Task DisposeAsync()
    {
        await _stop.CancelAsync();
        await _dispatcherLoop;
        await _consumer.StopAsync(CancellationToken.None);
        await _services.DisposeAsync();
        _stop.Dispose();
    }

    [Fact]
    public async Task TransientErrors_AreRetriedThroughTheOutbox_UntilSent()
    {
        var email = await CreateEmailAsync();
        _provider.FailNextSends(email.Id, times: 2);

        var stored = await WaitForStatusAsync(email.Id, EmailStatus.Sent);

        Assert.Equal(3, stored.Attempts);
        var attempts = await AttemptsAsync(email.Id);
        Assert.Equal(
            [AttemptOutcome.TransientError, AttemptOutcome.TransientError, AttemptOutcome.Success],
            attempts.OrderBy(a => a.AttemptNumber).Select(a => a.Outcome!.Value));

        // Cada retry foi um novo evento na Outbox, agendado para depois da falha.
        var events = await EventsForAsync(email.Id);
        Assert.Equal(3, events.Count);
        Assert.All(events, e => Assert.NotNull(e.PublishedAt));
        var failures = attempts.Where(a => a.Outcome == AttemptOutcome.TransientError)
            .OrderBy(a => a.AttemptNumber).ToList();
        var retries = events.OrderBy(e => e.AvailableAt).Skip(1).ToList();
        for (var i = 0; i < 2; i++)
            Assert.True(retries[i].AvailableAt >= failures[i].FinishedAt);
    }

    [Fact]
    public async Task WorkerDiesMidSend_EmailIsRecoveredAndSent()
    {
        // Estado deixado por um Worker que assumiu o e-mail e morreu: Processing,
        // lease vencido e tentativa sem resultado.
        var client = await sql.CreateClientAsync();
        var startedAt = DateTime.UtcNow.AddMinutes(-5);
        var email = Email.Create(client.Id, Guid.NewGuid(), "cliente@example.com", "Assunto", "Corpo", false, 5,
            startedAt);
        email.StartProcessing(startedAt, startedAt.AddMinutes(2));
        var deadAttempt = EmailAttempt.Start(email.Id, 1, startedAt, "worker-que-morreu");
        await using (var scope = _services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.Emails.Add(email);
            db.EmailAttempts.Add(deadAttempt);
            await db.SaveChangesAsync();
        }

        // Uma varredura do job de recuperação (como o AbandonedEmailRecoveryService faz).
        IReadOnlyList<Guid> abandoned;
        await using (var scope = _services.CreateAsyncScope())
            abandoned = await scope.ServiceProvider.GetRequiredService<RecoverAbandonedEmailsHandler>()
                .FindAbandonedAsync(100);
        Assert.Contains(email.Id, abandoned);
        await using (var scope = _services.CreateAsyncScope())
            Assert.True(await scope.ServiceProvider.GetRequiredService<RecoverAbandonedEmailsHandler>()
                .RecoverAsync(email.Id));

        // A partir daqui é o fluxo normal: Outbox -> RabbitMQ -> consumidor -> provedor.
        var stored = await WaitForStatusAsync(email.Id, EmailStatus.Sent);

        Assert.Equal(2, stored.Attempts);
        var attempts = (await AttemptsAsync(email.Id)).OrderBy(a => a.AttemptNumber).ToList();
        Assert.Equal([AttemptOutcome.Unknown, AttemptOutcome.Success], attempts.Select(a => a.Outcome!.Value));
        Assert.Equal("worker-que-morreu", attempts[0].WorkerId);
        Assert.Equal(1, _provider.SuccessesFor(email.Id));
    }

    [Fact]
    public async Task ProviderOutage_OpensTheCircuit_LosesNothing_AndResumes()
    {
        var availability = _services.GetRequiredService<IEmailSenderAvailability>();
        _provider.Down = true;

        var emails = new List<Email>();
        for (var i = 0; i < 6; i++)
            emails.Add(await CreateEmailAsync());

        // 1. Falhas seguidas abrem o circuito.
        await WaitUntilAsync(() => Task.FromResult(availability.RetryAfter is not null), () => "circuito não abriu");

        // 2. Com o circuito aberto, o provedor não é chamado: os e-mails são adiados.
        var callsWhenOpened = _provider.TotalCalls;
        await Task.Delay(TimeSpan.FromSeconds(1)); // menos que o BreakDuration (2 s)
        Assert.Equal(callsWhenOpened, _provider.TotalCalls);

        var duringOutage = await ReloadAsync(emails);
        Assert.DoesNotContain(duringOutage, e => e.Status == EmailStatus.Failed);
        Assert.Contains(duringOutage, e => e.LastError?.Contains("circuito aberto") == true);

        // 3. O provedor volta: tudo é enviado, uma vez cada, sem nenhum Failed.
        _provider.Down = false;
        foreach (var email in emails)
            await WaitForStatusAsync(email.Id, EmailStatus.Sent);

        Assert.All(emails, e => Assert.Equal(1, _provider.SuccessesFor(e.Id)));
        Assert.All(await ReloadAsync(emails), e => Assert.True(e.Attempts < e.MaxAttempts));
        Assert.Null(availability.RetryAfter);
    }

    // ---------- apoio ----------

    /// <summary>Loop do Dispatcher, como o OutboxDispatcherService, com varredura curta.</summary>
    private async Task RunDispatcherAsync(CancellationToken cancellationToken)
    {
        var options = new OutboxDispatcherOptions { InstanceId = "resilience-test", BatchSize = 50 };
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = _services.CreateAsyncScope();
                var dispatcher = new OutboxDispatcher(
                    scope.ServiceProvider.GetRequiredService<EmailService.Application.Abstractions.Messaging.IOutboxStore>(),
                    scope.ServiceProvider.GetRequiredService<EmailService.Application.Abstractions.Messaging.IMessagePublisher>(),
                    TimeProvider.System, options, NullLogger<OutboxDispatcher>.Instance);
                await dispatcher.DispatchBatchAsync(cancellationToken);
                await Task.Delay(100, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // Como o serviço real: uma varredura com erro não encerra o loop.
            }
        }
    }

    /// <summary>Cria o e-mail e o evento na Outbox na mesma transação, como a API faz.</summary>
    private async Task<Email> CreateEmailAsync()
    {
        var client = await sql.CreateClientAsync();
        var now = DateTime.UtcNow;
        var email = Email.Create(client.Id, Guid.NewGuid(), "cliente@example.com", "Assunto", "Corpo", false, 5, now);

        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.Emails.Add(email);
        db.OutboxMessages.Add(SendEmailMessage.ToOutbox(email, now, now));
        await db.SaveChangesAsync();
        return email;
    }

    private async Task<Email> WaitForStatusAsync(Guid emailId, EmailStatus status)
    {
        Email? stored = null;
        await WaitUntilAsync(async () =>
        {
            stored = (await ReloadAsync([emailId])).Single();
            return stored.Status == status;
        }, () => $"esperado {status}; último: {stored?.Status}, tentativas {stored?.Attempts}, erro '{stored?.LastError}'");
        return stored!;
    }

    private Task<List<Email>> ReloadAsync(IEnumerable<Email> emails) => ReloadAsync(emails.Select(e => e.Id));

    private async Task<List<Email>> ReloadAsync(IEnumerable<Guid> ids)
    {
        var list = ids.ToList();
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Emails.AsNoTracking().Where(e => list.Contains(e.Id)).ToListAsync();
    }

    private async Task<List<EmailAttempt>> AttemptsAsync(Guid emailId)
    {
        await using var scope = _services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .EmailAttempts.AsNoTracking().Where(a => a.EmailId == emailId).ToListAsync();
    }

    private async Task<List<OutboxMessage>> EventsForAsync(Guid emailId)
    {
        await using var scope = _services.CreateAsyncScope();
        var id = emailId.ToString();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>()
            .OutboxMessages.AsNoTracking().Where(o => o.Payload.Contains(id)).ToListAsync();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, Func<string> describe)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
                Assert.Fail("Tempo esgotado: " + describe());
            await Task.Delay(100);
        }
    }

    /// <summary>Provedor simulado que o teste derruba e levanta.</summary>
    private sealed class ControllableSender : IEmailSender
    {
        private readonly ConcurrentDictionary<Guid, int> _failuresLeft = new();
        private readonly ConcurrentDictionary<Guid, int> _successes = new();
        private int _calls;

        public volatile bool Down;
        public int TotalCalls => Volatile.Read(ref _calls);
        public int SuccessesFor(Guid emailId) => _successes.GetValueOrDefault(emailId);
        public void FailNextSends(Guid emailId, int times) => _failuresLeft[emailId] = times;

        public Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            if (Down)
                return Task.FromResult(new EmailSendResult(EmailSendStatus.TransientError, SmtpStatusCode: 421,
                    Error: "421 Serviço indisponível (simulado)"));

            if (_failuresLeft.TryGetValue(message.EmailId, out var left) && left > 0)
            {
                _failuresLeft[message.EmailId] = left - 1;
                return Task.FromResult(new EmailSendResult(EmailSendStatus.TransientError, SmtpStatusCode: 451,
                    Error: "451 Tente mais tarde (simulado)"));
            }

            _successes.AddOrUpdate(message.EmailId, 1, (_, n) => n + 1);
            return Task.FromResult(EmailSendResult.Success("fake-" + Guid.NewGuid().ToString("N")));
        }
    }
}
