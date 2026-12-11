using System.Net;
using System.Text.Json;
using LiveExchangeRates.Models.Common;
using Microsoft.Data.SqlClient;

namespace LiveExchangeRates.Middleware;

/// <summary>
/// Global exception-handling middleware translating domain exceptions into structured HTTP responses.
/// </summary>
public sealed class ExceptionHandlingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionHandlingMiddleware> _logger;
    private readonly IHostEnvironment _environment;

    public ExceptionHandlingMiddleware(
        RequestDelegate next,
        ILogger<ExceptionHandlingMiddleware> logger,
        IHostEnvironment environment)
    {
        _next = next;
        _logger = logger;
        _environment = environment;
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
        var (statusCode, message) = exception switch
        {
            ArgumentOutOfRangeException or ArgumentException => (HttpStatusCode.BadRequest, exception.Message),
            InvalidOperationException => (HttpStatusCode.ServiceUnavailable, exception.Message),
            SqlException sqlEx => (HttpStatusCode.BadGateway,
                _environment.IsDevelopment()
                    ? sqlEx.Message
                    : "Unable to query the live rates database."),
            OperationCanceledException => (HttpStatusCode.BadRequest, "The request was canceled."),
            _ => (HttpStatusCode.InternalServerError, "An unexpected error occurred while processing the request.")
        };

        if (statusCode is HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway)
        {
            _logger.LogError(exception, "Error ({StatusCode}) while processing {Method} {Path}",
                (int)statusCode,
                context.Request.Method,
                context.Request.Path);
        }
        else
        {
            _logger.LogWarning("Handled domain error ({StatusCode}): {Message}", (int)statusCode, exception.Message);
        }

        context.Response.StatusCode = (int)statusCode;
        context.Response.ContentType = "application/json";

        var payload = ApiResponse<object>.Fail(message);
        await context.Response.WriteAsync(JsonSerializer.Serialize(payload));
    }
}
