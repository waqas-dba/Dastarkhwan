using Dastarkhwan.Web.ErrorHandling;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;
using System.Diagnostics;
using System.Text.Json;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Isolation;

namespace Dastarkhwan.Web.ErrorHandling;

/// <summary>Central exception-handling middleware converting platform exceptions to RFC 9457 Problem Details.</summary>
public sealed class PlatformExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<PlatformExceptionMiddleware> _logger;
    private readonly IMonitoringExceptionReporter _monitoringReporter;

    public PlatformExceptionMiddleware(
        RequestDelegate next,
        ILogger<PlatformExceptionMiddleware> logger,
        IMonitoringExceptionReporter monitoringReporter)
    {
        _next = next;
        _logger = logger;
        _monitoringReporter = monitoringReporter;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            await HandleExceptionAsync(context, ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        var traceId = Activity.Current?.Id ?? context.TraceIdentifier;

        // The client went away: nothing to send and nothing worth alerting on.
        if (exception is OperationCanceledException && context.RequestAborted.IsCancellationRequested)
        {
            _logger.LogDebug("Request {Path} was cancelled by the client (TraceId: {TraceId}).",
                context.Request.Path, traceId);
            if (!context.Response.HasStarted)
                context.Response.StatusCode = 499;
            return;
        }

        var (statusCode, errorCode, detail, logLevel) = MapException(exception);

        _logger.Log(logLevel, exception,
            "Request failed {ErrorCode} at {Path} (TraceId: {TraceId})",
            errorCode, context.Request.Path, traceId);

        // FA-MON-01: forward unhandled HTTP 500s to Dastarkhwan Monitoring
        // (config-gated OFF by default, fire-and-forget, sanitized; never
        // 4xx/validation/auth failures, never delays or fails the response).
        // correlationId is the traceId, captured while Activity is current.
        if (statusCode == StatusCodes.Status500InternalServerError)
        {
            var correlationId = Activity.Current?.TraceId.ToString();
            if (string.IsNullOrEmpty(correlationId) || correlationId.All(c => c == '0'))
                correlationId = context.TraceIdentifier;
            _monitoringReporter.TryReport(
                exception, context.Request.Path.Value, statusCode, correlationId);
        }

        if (context.Response.HasStarted)
        {
            _logger.LogWarning(
                "Exception {ErrorCode} at {Path} (TraceId: {TraceId}) could not be written: response already started.",
                errorCode, context.Request.Path, traceId);
            return;
        }

        // The canonical envelope (D-059, API-2): the factory derives the
        // generic title from the status and emits no instance — this handler
        // used to pass the request path as instance and speak its own
        // snake_case codes; both divergences are gone (see ErrorCodes).
        var result = ProblemDetailsFactory.Create(
            errorCode: errorCode,
            detail: detail,
            statusCode: statusCode,
            traceId: traceId);

        await result.ExecuteAsync(context);
    }

    // Only exceptions that genuinely describe a client or state problem are mapped to 4xx. Anything else is a
    // server fault: a stray ArgumentException or InvalidOperationException is a bug and must not be reported as
    // a "bad request" (that hid DI, EF and concurrency failures before).
    private static (int StatusCode, string ErrorCode, string Detail, LogLevel LogLevel) MapException(Exception exception)
    {
        return exception switch
        {
            // E-06: preserve the framework status (413 payload too large,
            // 414 URI too long, 431 headers too large, 400 malformed)
            // instead of flattening everything to 400.
            BadHttpRequestException bad =>
                (bad.StatusCode, bad.StatusCode switch
                    {
                        StatusCodes.Status413PayloadTooLarge => "payload_too_large",
                        StatusCodes.Status414UriTooLong => "uri_too_long",
                        StatusCodes.Status431RequestHeaderFieldsTooLarge => "headers_too_large",
                        _ => ErrorCodes.ValidationFailed
                    },
                    bad.StatusCode switch
                    {
                        StatusCodes.Status413PayloadTooLarge => "The request payload is too large.",
                        StatusCodes.Status414UriTooLong => "The request URI is too long.",
                        StatusCodes.Status431RequestHeaderFieldsTooLarge => "The request headers are too large.",
                        _ => "The request body is malformed or invalid."
                    }, LogLevel.Warning),
            JsonException =>
                (StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                    "The request body is malformed or invalid.", LogLevel.Warning),
            TenantNotResolvedException =>
                (StatusCodes.Status400BadRequest, ErrorCodes.TenantRequired,
                    "This operation requires a tenant context.", LogLevel.Warning),
            TenantIsolationException =>
                (StatusCodes.Status403Forbidden, ErrorCodes.Forbidden,
                    "The operation is not permitted for this tenant.", LogLevel.Warning),
            KeyNotFoundException =>
                (StatusCodes.Status404NotFound, ErrorCodes.NotFound,
                    "The requested resource was not found.", LogLevel.Warning),
            UnauthorizedAccessException =>
                (StatusCodes.Status401Unauthorized, ErrorCodes.NotAuthenticated,
                    "Authentication is required.", LogLevel.Warning),
            DbUpdateConcurrencyException =>
                (StatusCodes.Status409Conflict, ErrorCodes.ConcurrencyFailure,
                    "The record was modified by another request. Please reload and try again.", LogLevel.Warning),
            DbUpdateException dbEx when IsConstraintViolation(dbEx) =>
                (StatusCodes.Status409Conflict, ErrorCodes.Conflict,
                    "The request conflicts with an existing record or constraint.", LogLevel.Warning),
            DbUpdateException dbEx when IsTransient(dbEx.InnerException) =>
                (StatusCodes.Status503ServiceUnavailable, ErrorCodes.DatabaseUnavailable,
                    "The database is temporarily unavailable. Please retry.", LogLevel.Error),
            NpgsqlException npgEx when npgEx.IsTransient =>
                (StatusCodes.Status503ServiceUnavailable, ErrorCodes.DatabaseUnavailable,
                    "The database is temporarily unavailable. Please retry.", LogLevel.Error),
            DbUpdateException =>
                (StatusCodes.Status500InternalServerError, ErrorCodes.DatabaseUnavailable,
                    "A database operation failed.", LogLevel.Error),
            OperationCanceledException =>
                // Not the client: a server-side timeout (HttpClient, command timeout, linked token).
                (StatusCodes.Status504GatewayTimeout, ErrorCodes.RequestCancelled,
                    "The operation timed out.", LogLevel.Warning),
            _ =>
                (StatusCodes.Status500InternalServerError, ErrorCodes.InternalError,
                    "An unexpected error occurred.", LogLevel.Error)
        };
    }

    private static bool IsTransient(Exception? ex) => ex is NpgsqlException { IsTransient: true };

    private static bool IsConstraintViolation(DbUpdateException dbEx)
    {
        // The whole inner-exception chain is walked because EF Core may wrap the
        // provider exception (mirrors SubscriptionService.IsUniqueViolation, D-045).
        for (Exception? current = dbEx; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres.SqlState switch
                {
                    "23505" => true,
                    "23514" => true,
                    "23503" => true,
                    "23P01" => true,
                    "40001" => true, // serialization failure
                    "40P01" => true, // deadlock detected
                    _ => false
                };
            }
        }

        return false;
    }
}

public static class PlatformExceptionMiddlewareExtensions
{
    public static IApplicationBuilder UsePlatformExceptionHandler(this IApplicationBuilder builder)
        => builder.UseMiddleware<PlatformExceptionMiddleware>();
}
