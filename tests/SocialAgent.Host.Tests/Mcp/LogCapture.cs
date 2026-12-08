using System.Collections.Concurrent;
using Serilog.Core;
using Serilog.Events;

namespace SocialAgent.Host.Tests.Mcp;

/// <summary>Everything the host logs through Serilog, after its filters.</summary>
internal sealed class LogCapture : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();

    public IReadOnlyList<LogEvent> Events => [.. _events];

    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);

    /// <summary>Serilog's request log line for each completed request to <paramref name="path"/>.</summary>
    public IReadOnlyList<LogEvent> Requests(string path) =>
        [.. Events.Where(e => Scalar(e, "SourceContext") == "Serilog.AspNetCore.RequestLoggingMiddleware" && Scalar(e, "RequestPath") == path)];

    /// <summary>Waits for a log event matching <paramref name="match"/>.</summary>
    public async Task<LogEvent> WaitForAsync(Func<IReadOnlyList<LogEvent>, LogEvent?> match, TimeSpan patience)
    {
        using var deadline = new CancellationTokenSource(patience);
        while (true)
        {
            if (match(Events) is { } found)
            {
                return found;
            }
            await Task.Delay(20, deadline.Token);
        }
    }

    public static string? Scalar(LogEvent e, string property) =>
        e.Properties.TryGetValue(property, out var value) && value is ScalarValue { Value: var v } ? v?.ToString() : null;
}
