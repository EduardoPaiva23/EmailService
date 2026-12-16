using EmailService.API.Authentication;
using EmailService.API.Middleware;
using EmailService.Application.UseCases.GetEmailStatus;
using EmailService.Application.UseCases.ListEmails;
using EmailService.Application.UseCases.ManageEmail;
using EmailService.Application.UseCases.SendEmail;
using EmailService.Domain.Enums;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace EmailService.API.Controllers;

/// <summary>Corpo do POST. Campos anuláveis: a validação fica no FluentValidation.</summary>
public sealed record SendEmailRequest(string? To, string? Subject, string? Body, bool IsHtml);

public sealed record EmailAcceptedResponse(Guid Id, EmailStatus Status, DateTime CreatedAt);

[ApiController]
[Route("api/v1/emails")]
[Authorize]
public sealed class EmailsController : ControllerBase
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";
    public const string ReplayedHeader = "Idempotent-Replayed";

    [HttpPost]
    [ProducesResponseType<EmailAcceptedResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Send(
        [FromBody] SendEmailRequest request,
        [FromHeader(Name = IdempotencyKeyHeader)] string? idempotencyKey,
        [FromServices] IValidator<SendEmailCommand> validator,
        [FromServices] SendEmailHandler handler,
        CancellationToken cancellationToken)
    {
        var command = new SendEmailCommand(
            User.GetClientId(),
            idempotencyKey ?? "",
            CorrelationIdMiddleware.Get(HttpContext),
            request.To ?? "",
            request.Subject ?? "",
            request.Body ?? "",
            request.IsHtml);

        var validation = await validator.ValidateAsync(command, cancellationToken);
        if (!validation.IsValid)
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));

        var result = await handler.HandleAsync(command, cancellationToken);
        if (result.Replayed)
            Response.Headers[ReplayedHeader] = "true";

        return Accepted($"/api/v1/emails/{result.Id}", new EmailAcceptedResponse(result.Id, result.Status, result.CreatedAt));
    }

    /// <summary>
    /// Histórico do cliente, do mais novo para o mais antigo. Para a próxima
    /// página, repita a chamada com <c>cursor</c> = <c>nextCursor</c> da resposta.
    /// </summary>
    /// <param name="createdFrom">Início do período (inclusivo), ISO 8601 com fuso.</param>
    /// <param name="createdTo">Fim do período (exclusivo), ISO 8601 com fuso.</param>
    [HttpGet]
    [ProducesResponseType<EmailPage>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> List(
        [FromQuery] EmailStatus? status,
        [FromQuery] DateTimeOffset? createdFrom,
        [FromQuery] DateTimeOffset? createdTo,
        [FromQuery] string? cursor,
        [FromServices] IValidator<ListEmailsQuery> validator,
        [FromServices] ListEmailsHandler handler,
        CancellationToken cancellationToken,
        [FromQuery] int limit = ListEmailsQuery.DefaultLimit)
    {
        // DateTimeOffset e não DateTime: o binder converteria um DateTime com
        // "Z" para o fuso local do servidor. Aqui tudo vira UTC, como no banco.
        var query = new ListEmailsQuery(
            User.GetClientId(), status, createdFrom?.UtcDateTime, createdTo?.UtcDateTime, cursor, limit);

        var validation = await validator.ValidateAsync(query, cancellationToken);
        if (!validation.IsValid)
            return ValidationProblem(new ValidationProblemDetails(validation.ToDictionary()));

        return Ok(await handler.HandleAsync(query, cancellationToken));
    }

    /// <summary>Cancela um e-mail ainda Pending. Em qualquer outro status: 409.</summary>
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType<EmailStatusResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Cancel(
        Guid id,
        [FromServices] CancelEmailHandler handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(new EmailCommand(User.GetClientId(), id), cancellationToken);
        return result is null ? NotFoundProblem() : Ok(result);
    }

    /// <summary>
    /// Agenda um novo envio de um e-mail Failed. 202: o envio é assíncrono,
    /// como no POST original. Em qualquer outro status: 409.
    /// </summary>
    [HttpPost("{id:guid}/retry")]
    [ProducesResponseType<EmailStatusResult>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Retry(
        Guid id,
        [FromServices] RetryEmailHandler handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(new EmailCommand(User.GetClientId(), id), cancellationToken);
        return result is null ? NotFoundProblem() : Accepted($"/api/v1/emails/{result.Id}", result);
    }

    // E-mail de outro cliente responde igual a inexistente: não revela que o id existe.
    private ObjectResult NotFoundProblem() =>
        Problem(statusCode: StatusCodes.Status404NotFound, title: "E-mail não encontrado");

    [HttpGet("{id:guid}")]
    [ProducesResponseType<EmailStatusResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(
        Guid id,
        [FromServices] GetEmailStatusHandler handler,
        CancellationToken cancellationToken)
    {
        var result = await handler.HandleAsync(new GetEmailStatusQuery(User.GetClientId(), id), cancellationToken);
        return result is null ? NotFoundProblem() : Ok(result);
    }
}
