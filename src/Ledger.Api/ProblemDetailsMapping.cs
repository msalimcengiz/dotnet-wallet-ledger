using FluentValidation;
using Ledger.Application;
using Ledger.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;

namespace Ledger.Api;

/// <summary>Maps every expected failure to an RFC 9457 problem document with a stable <c>code</c>.</summary>
public sealed class LedgerExceptionHandler(IProblemDetailsService problems, ILogger<LedgerExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext http, Exception exception, CancellationToken ct)
    {
        var (status, code, title) = exception switch
        {
            ValidationException => (400, "validation_failed", "The request is not valid."),
            BadHttpRequestException e => (e.StatusCode, "bad_request", "The request could not be read."),
            NotFoundException e => (404, "not_found", e.Message),
            ForbiddenException e => (403, "forbidden", e.Message),
            IdempotencyKeyReuseException e => (409, "idempotency_key_reused", e.Message),
            DomainException e => (422, e.Code, e.Message),
            RetriesExhaustedException e => (503, "busy", e.Message),
            TransientStoreException or SqlException or TimeoutException => (503, "store_unavailable", "The database is not reachable right now."),
            _ => (500, "internal_error", "Unexpected error."),
        };

        if (status == 500) logger.LogError(exception, "Unhandled exception");
        else if (status == 503) logger.LogWarning("Returning 503 {Code}: {Message}", code, exception.Message);

        var problem = new ProblemDetails { Status = status, Title = title };
        problem.Extensions["code"] = code;
        if (exception is ValidationException v)
            problem.Extensions["errors"] = v.Errors.GroupBy(e => e.PropertyName).ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray());
        if (status == 503) http.Response.Headers.RetryAfter = "1"; // nothing was written; the same Idempotency-Key can be sent again

        http.Response.StatusCode = status;
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = http, ProblemDetails = problem, Exception = exception });
    }
}
