namespace LiveExchangeRates.Models.Common;

/// <summary>
/// Standard API envelope for consistent responses across endpoints.
/// </summary>
public sealed class ApiResponse<T>
{
    public bool Success { get; init; }

    public string Message { get; init; } = string.Empty;

    public T? Data { get; init; }

    public DateTime TimestampUtc { get; init; } = DateTime.UtcNow;

    public static ApiResponse<T> Ok(T data, string message = "Request completed successfully.") =>
        new()
        {
            Success = true,
            Message = message,
            Data = data,
            TimestampUtc = DateTime.UtcNow
        };

    public static ApiResponse<T> Fail(string message) =>
        new()
        {
            Success = false,
            Message = message,
            Data = default,
            TimestampUtc = DateTime.UtcNow
        };
}
