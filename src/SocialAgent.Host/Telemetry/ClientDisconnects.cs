using Serilog.Events;

namespace SocialAgent.Host.Telemetry;

/// <summary>
/// A client hanging up is how long-lived MCP requests (<c>events/stream</c>,
/// <c>subscriptions/listen</c>) normally end, and how a client cancels anything else, so it is not
/// an error. The MCP SDK treats it as one: it lets the request's
/// <see cref="OperationCanceledException"/> escape the HTTP pipeline, which request logging records
/// as a 500 at Error, and it logs the cancelled handler as a Warning with a stack trace.
/// </summary>
internal static class ClientDisconnects
{
    /// <summary>"Client closed request": the status nginx logs when the client left before any response.</summary>
    public const int ClientClosedRequest = 499;

    /// <summary>
    /// Middleware, after request logging: ends a request whose client has gone away instead of failing
    /// it. Only a cancellation while the request is aborted is swallowed; there is nobody to answer.
    /// </summary>
    public static async Task EndQuietlyAsync(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // A stream has already sent its 200, which stands; otherwise say the client left.
            if (!context.Response.HasStarted)
            {
                context.Response.StatusCode = ClientClosedRequest;
            }
        }
    }

    /// <summary>
    /// The MCP SDK's warning that a request was cancelled by its caller (it hung up, or sent
    /// <c>notifications/cancelled</c>): the request log line already records it. A cancellation
    /// caused by a timeout is still logged.
    /// </summary>
    public static bool IsCancelledMcpRequest(LogEvent e) =>
        e.Level == LogEventLevel.Warning
        && e.Exception is OperationCanceledException { InnerException: not TimeoutException }
        && e.Properties.TryGetValue("SourceContext", out var source)
        && source is ScalarValue { Value: string category }
        && category.StartsWith("ModelContextProtocol.", StringComparison.Ordinal);
}
