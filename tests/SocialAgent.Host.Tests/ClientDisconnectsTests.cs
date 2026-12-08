using Microsoft.AspNetCore.Http;
using Serilog.Events;
using Serilog.Parsing;
using SocialAgent.Host.Telemetry;

namespace SocialAgent.Host.Tests;

/// <summary>
/// The edges of <see cref="ClientDisconnects"/>; <c>McpEventsTests</c> covers a real stream's hang-up
/// through the host.
/// </summary>
[TestClass]
public sealed class ClientDisconnectsTests
{
    [TestMethod]
    public async Task A_cancellation_after_the_client_left_ends_the_request_as_closed()
    {
        using var aborted = new CancellationTokenSource();
        var context = new DefaultHttpContext { RequestAborted = aborted.Token };
        await aborted.CancelAsync();

        await ClientDisconnects.EndQuietlyAsync(context, _ => throw new OperationCanceledException(aborted.Token));

        Assert.AreEqual(ClientDisconnects.ClientClosedRequest, context.Response.StatusCode);
    }

    [TestMethod]
    public async Task A_cancellation_while_the_client_is_still_there_is_a_failure()
    {
        var context = new DefaultHttpContext();

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            ClientDisconnects.EndQuietlyAsync(context, _ => throw new OperationCanceledException()));
    }

    [TestMethod]
    public async Task Any_other_failure_is_still_a_failure_after_the_client_left()
    {
        using var aborted = new CancellationTokenSource();
        var context = new DefaultHttpContext { RequestAborted = aborted.Token };
        await aborted.CancelAsync();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            ClientDisconnects.EndQuietlyAsync(context, _ => throw new InvalidOperationException()));
    }

    [TestMethod]
    public void Only_the_MCP_SDKs_warning_about_a_caller_cancelling_is_dropped()
    {
        const string Sdk = "ModelContextProtocol.Server.McpServer";

        Assert.IsTrue(ClientDisconnects.IsCancelledMcpRequest(Log(Sdk, LogEventLevel.Warning, new OperationCanceledException())));
        Assert.IsTrue(ClientDisconnects.IsCancelledMcpRequest(Log(Sdk, LogEventLevel.Warning, new TaskCanceledException())));

        Assert.IsFalse(ClientDisconnects.IsCancelledMcpRequest(
            Log(Sdk, LogEventLevel.Warning, new TaskCanceledException("timed out", new TimeoutException()))), "a timeout");
        Assert.IsFalse(ClientDisconnects.IsCancelledMcpRequest(Log(Sdk, LogEventLevel.Warning, new InvalidOperationException())), "another failure");
        Assert.IsFalse(ClientDisconnects.IsCancelledMcpRequest(Log(Sdk, LogEventLevel.Error, new OperationCanceledException())), "an error");
        Assert.IsFalse(ClientDisconnects.IsCancelledMcpRequest(
            Log("SocialAgent.Host.Services.SocialMediaPollingService", LogEventLevel.Warning, new OperationCanceledException())), "our own code");
        Assert.IsFalse(ClientDisconnects.IsCancelledMcpRequest(Log(null, LogEventLevel.Warning, new OperationCanceledException())), "no category");
    }

    private static LogEvent Log(string? category, LogEventLevel level, Exception exception) => new(
        DateTimeOffset.UtcNow, level, exception, new MessageTemplateParser().Parse("request handler failed"),
        category is null ? [] : [new LogEventProperty("SourceContext", new ScalarValue(category))]);
}
