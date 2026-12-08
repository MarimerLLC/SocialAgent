using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SocialAgent.Host.Tests.Mcp.Events;

/// <summary>One POST the receiver got.</summary>
internal sealed record ReceivedWebhook(IReadOnlyDictionary<string, string> Headers, string Body)
{
    public JsonObject Json => JsonNode.Parse(Body)!.AsObject();

    public string Header(string name) => Headers[name.ToLowerInvariant()];
}

/// <summary>
/// A real HTTP webhook endpoint on loopback, standing in for RockBot's gateway: it answers the
/// verification challenge and records every POST.
/// </summary>
internal sealed class WebhookReceiver : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly Channel<ReceivedWebhook> _events = Channel.CreateUnbounded<ReceivedWebhook>();

    private WebhookReceiver(WebApplication app) => _app = app;

    /// <summary>Statuses to answer event deliveries with, in order; 200 once they run out.</summary>
    public ConcurrentQueue<int> Statuses { get; } = new();

    /// <summary>Whether to echo the challenge back.</summary>
    public bool EchoChallenge { get; set; } = true;

    public ConcurrentQueue<ReceivedWebhook> Verifications { get; } = new();

    public string Url { get; private set; } = "";

    public static async Task<WebhookReceiver> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var receiver = new WebhookReceiver(app);
        app.MapPost("/hook", (Delegate)receiver.HandleAsync);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        receiver.Url = address + "/hook";
        return receiver;
    }

    public async Task<ReceivedWebhook> NextAsync() =>
        await _events.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(15));

    public async Task<IReadOnlyList<ReceivedWebhook>> ReceiveForAsync(TimeSpan window)
    {
        var received = new List<ReceivedWebhook>();
        using var settle = new CancellationTokenSource(window);
        try
        {
            while (true)
            {
                received.Add(await _events.Reader.ReadAsync(settle.Token));
            }
        }
        catch (OperationCanceledException)
        {
        }
        return received;
    }

    private async Task<IResult> HandleAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync();
        var headers = context.Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString());
        var received = new ReceivedWebhook(headers, body);

        if (received.Json["type"]?.GetValue<string>() == "verification")
        {
            Verifications.Enqueue(received);
            return EchoChallenge
                ? Results.Json(new { challenge = received.Json["challenge"]!.GetValue<string>() })
                : Results.Json(new { challenge = "wrong" });
        }

        _events.Writer.TryWrite(received);
        return Statuses.TryDequeue(out var status) ? Results.StatusCode(status) : Results.Ok();
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();
}
