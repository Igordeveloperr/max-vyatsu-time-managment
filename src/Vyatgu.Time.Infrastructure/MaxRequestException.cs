using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Microsoft.Extensions.Logging;

namespace Vyatgu.Time.Infrastructure;

/// <summary>Contains only diagnostic fields safe to log, never a request URI, body or credentials.</summary>
public sealed class MaxRequestException(string operation, HttpStatusCode? status, string category,
    string? apiCode = null, string? transportError = null, string? socketError = null,
    int? retryAfterSeconds = null)
    : HttpRequestException("MAX request failed; see structured diagnostic fields.", null, status)
{
    public string Operation { get; } = operation;
    public string Category { get; } = category;
    public string? ApiCode { get; } = apiCode;
    public string? TransportError { get; } = transportError;
    public string? SocketError { get; } = socketError;
    public int? RetryAfterSeconds { get; } = retryAfterSeconds;

    public static MaxRequestException Transport(string operation, HttpRequestException exception)
    {
        SocketException? socket = null;
        var tls = exception.HttpRequestError == System.Net.Http.HttpRequestError.SecureConnectionError;
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException) tls = true;
            if (current is SocketException network) socket = network;
        }
        var category = tls ? "tls" : exception.HttpRequestError == System.Net.Http.HttpRequestError.NameResolutionError
            ? "dns" : "network";
        return new(operation, exception.StatusCode, category, transportError: exception.HttpRequestError.ToString(),
            socketError: socket?.SocketErrorCode.ToString());
    }
}

public static class MaxDiagnostics
{
    public static void LogFailure(ILogger logger, Exception exception, string stage, int attempt, double retrySeconds)
    {
        var failure = exception as MaxRequestException;
        var http = exception as HttpRequestException;
        var status = http?.StatusCode is { } code ? (int?)code : null;
        var hint = failure?.Category switch
        {
            "configuration" => "Check bot token formatting: remove accidental line breaks and surrounding quotes; do not log the value.",
            "tls" => "Check the server certificate chain, trusted CA certificates and system clock; keep TLS verification enabled.",
            "dns" => "Check DNS resolution and container network connectivity.",
            "timeout" => "The request timed out; check connectivity and MAX availability.",
            "invalid_json" => "MAX or an intermediary returned a response that is not valid JSON.",
            _ => status switch
            {
                400 => "MAX rejected the request parameters; check the API code and request format.",
                401 => "MAX rejected authentication; check that the configured bot token is valid.",
                403 => "MAX denied the operation; check bot access and platform restrictions.",
                404 => "Check the configured API base address and endpoint.",
                409 => "Check for an active webhook or another polling instance of this bot.",
                429 => "MAX rate limit reached; respect Retry-After and check for duplicate polling instances.",
                >= 500 => "MAX or an intermediary is unavailable; retry with backoff.",
                _ => "Check the category, HTTP status and API error code; response bodies are deliberately omitted."
            }
        };
        // Never pass the original exception to the logger: its message/stack can contain URLs or secrets.
        logger.LogWarning(
            "MAX request failed: operation={Operation}; category={Category}; http_status={HttpStatus}; " +
            "api_code={ApiCode}; transport={Transport}; socket={Socket}; error_type={ErrorType}; " +
            "attempt={Attempt}; retry_seconds={RetrySeconds}; server_retry_after={ServerRetryAfter}. Hint: {Hint}",
            failure?.Operation ?? stage, failure?.Category ?? "processing", status,
            failure?.ApiCode ?? "none", failure?.TransportError ?? "none", failure?.SocketError ?? "none",
            exception.GetType().Name, attempt, retrySeconds, failure?.RetryAfterSeconds, hint);
    }
}
