using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SocialAgent.Host.Mcp.Events.Webhooks;
using SocialAgent.Host.Services;

namespace SocialAgent.Host.Mcp.Events;

// Custom request handlers are the SDK's way to add an extension's methods (its Tasks extension
// uses them too); they are marked for evaluation, like the extension itself.
#pragma warning disable MCPEXP002

/// <summary>
/// The MCP Events extension (SEP-3415, <c>io.modelcontextprotocol/events</c>): <c>social.mention</c>
/// and <c>social.reply</c>, delivered by poll, push (<c>events/stream</c>) or webhook
/// (<c>events/subscribe</c>). The SDK has no Events support, so these are raw request handlers.
/// </summary>
internal sealed class SocialEvents(
    SocialEventSource source,
    WebhookSubscriptions webhooks,
    ISocialChanges changes,
    IOptions<EventsOptions> options,
    IConfiguration configuration,
    IHostEnvironment environment,
    TimeProvider time)
{
    private readonly EventsOptions _options = options.Value;
    private readonly ConcurrentDictionary<string, int> _streamsByCaller = new();

    /// <summary>Advertises the extension and adds its methods to the MCP server.</summary>
    public void Register(McpServerOptions server)
    {
        server.Capabilities ??= new ServerCapabilities();
        server.Capabilities.Extensions ??= new Dictionary<string, object>();
        // The event types never change at runtime, so no listChanged.
        server.Capabilities.Extensions[SocialEventTypes.ExtensionId] = new JsonObject();

        var handlers = server.RequestHandlers ??= [];
        handlers.Add(new McpServerRequestHandler { Method = "events/list", Handler = ListAsync });
        handlers.Add(new McpServerRequestHandler { Method = "events/poll", RoutingNameParameter = "name", Handler = PollAsync });
        handlers.Add(new McpServerRequestHandler { Method = "events/stream", RoutingNameParameter = "name", Handler = StreamAsync });
        if (_options.Webhooks.Enabled)
        {
            handlers.Add(new McpServerRequestHandler { Method = "events/subscribe", RoutingNameParameter = "name", Handler = SubscribeAsync });
            handlers.Add(new McpServerRequestHandler { Method = "events/unsubscribe", RoutingNameParameter = "name", Handler = UnsubscribeAsync });
        }
    }

    private ValueTask<JsonNode?> ListAsync(JsonRpcRequest request, CancellationToken ct) =>
        ValueTask.FromResult<JsonNode?>(new JsonObject
        {
            ["resultType"] = "complete",
            ["events"] = new JsonArray([.. SocialEventTypes.All.Select(t =>
                (JsonNode)SocialEventTypes.Describe(t, source.ProviderIds, _options.Webhooks.Enabled))]),
        });

    private async ValueTask<JsonNode?> PollAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var p = Params(request);
        var (type, arguments) = Subscription(p);
        var maxEvents = OptionalInt(p, "maxEvents") ?? _options.MaxEventsPerPoll;
        if (maxEvents < 1)
        {
            throw EventErrors.InvalidParams("maxEvents must be at least 1.");
        }
        maxEvents = Math.Min(maxEvents, _options.MaxEventsPerPoll);

        var (start, truncated) = await source.ResolveStartAsync(type, arguments, Cursor(p), OptionalLong(p, "maxAgeMs"), ct);
        var page = await source.ReadAsync(type, arguments, start, maxEvents, ct);
        return new JsonObject
        {
            ["resultType"] = "complete",
            ["events"] = new JsonArray([.. page.Events.Select(e => (JsonNode)e.ToOccurrence(cursor: null))]),
            ["cursor"] = EventCursor.Encode(page.End),
            ["truncated"] = truncated,
            ["hasMore"] = page.HasMore,
            // Nothing new can appear before the next provider poll.
            ["nextPollMs"] = page.HasMore ? 0 : (long)TimeSpan.FromMinutes(configuration.GetValue("SocialAgent:PollingIntervalMinutes", 5.0)).TotalMilliseconds,
        };
    }

    private async ValueTask<JsonNode?> StreamAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var p = Params(request);
        var (type, arguments) = Subscription(p);
        var transport = request.Context?.RelatedTransport
            ?? throw new McpProtocolException("events/stream needs a transport that can stream.", McpErrorCode.InternalError);
        var heartbeatMs = Math.Clamp(OptionalInt(p, "heartbeatMs") ?? _options.DefaultHeartbeatMs, _options.MinHeartbeatMs, _options.MaxHeartbeatMs);
        // The request id as sent (a number stays a number), as clients match on it.
        var subscriptionId = JsonSerializer.SerializeToNode(request.Id, McpJsonUtilities.DefaultOptions);
        var caller = request.Context?.User?.Identity is { IsAuthenticated: true } identity ? identity.Name ?? "authenticated" : "anonymous";

        if (_streamsByCaller.AddOrUpdate(caller, 1, (_, n) => n + 1) > _options.MaxStreamsPerCaller)
        {
            _streamsByCaller.AddOrUpdate(caller, 0, (_, n) => n - 1);
            throw EventErrors.ResourceExhausted("event streams", _options.MaxStreamsPerCaller);
        }
        try
        {
            // Listen before reading, so nothing stored in between is missed.
            var wake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
            using var listening = changes.Subscribe(change =>
            {
                if (change.Kind == SocialChangeKind.Mentions && (arguments.ProviderId is null || arguments.ProviderId == change.ProviderId))
                {
                    wake.Writer.TryWrite(true);
                }
            });

            var (position, truncated) = await source.ResolveStartAsync(type, arguments, Cursor(p), OptionalLong(p, "maxAgeMs"), ct);
            await SendAsync(transport, "notifications/events/active", subscriptionId, new JsonObject
            {
                ["cursor"] = EventCursor.Encode(position),
                ["truncated"] = truncated,
                ["heartbeatMs"] = heartbeatMs,
            }, ct);
            var lastSent = time.GetUtcNow();
            var heartbeat = TimeSpan.FromMilliseconds(heartbeatMs);

            var endAt = lastSent.AddMinutes(_options.StreamMinutes);
            while (true)
            {
                var page = await source.ReadAsync(type, arguments, position, 50, ct);
                foreach (var e in page.Events)
                {
                    await SendAsync(transport, "notifications/events/event", subscriptionId, e.ToOccurrence(EventCursor.Encode(e.Position)), ct);
                    lastSent = time.GetUtcNow();
                }
                position = page.End;
                if (page.HasMore)
                {
                    continue;
                }

                var now = time.GetUtcNow();
                if (now >= endAt)
                {
                    break;
                }
                // Heartbeats count from the last thing sent, so a wake-up that found nothing for
                // this stream doesn't push the next one back.
                if (now - lastSent >= heartbeat)
                {
                    await SendAsync(transport, "notifications/events/heartbeat", subscriptionId,
                        new JsonObject { ["cursor"] = EventCursor.Encode(position) }, ct);
                    lastSent = now;
                }
                var untilHeartbeat = lastSent + heartbeat - now;
                var untilEnd = endAt - now;
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(untilHeartbeat < untilEnd ? untilHeartbeat : untilEnd);
                try
                {
                    await wake.Reader.ReadAsync(idle.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                }
            }

            // Time is up: the client resumes from its last cursor on a new stream.
            return new JsonObject
            {
                ["resultType"] = "complete",
                ["_meta"] = new JsonObject { [MetaKeys.SubscriptionId] = subscriptionId?.DeepClone() },
            };
        }
        finally
        {
            _streamsByCaller.AddOrUpdate(caller, 0, (_, n) => n - 1);
        }
    }

    private async ValueTask<JsonNode?> SubscribeAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var p = Params(request);
        var (type, arguments) = Subscription(p);
        var principal = Principal(request);
        var delivery = p["delivery"] as JsonObject ?? throw EventErrors.InvalidParams("delivery is required: { mode: \"webhook\", url, secret }.");
        var mode = OptionalString(delivery, "mode") ?? "webhook";
        if (mode != "webhook")
        {
            throw EventErrors.Unsupported("delivery.mode", mode);
        }
        var url = CallbackUrl(delivery);
        var secret = WebhookSignature.ParseSecret(OptionalString(delivery, "secret"))
            ?? throw EventErrors.InvalidParams("delivery.secret must be \"whsec_\" followed by base64 of 24 to 64 random bytes.");

        return await webhooks.SubscribeAsync(
            new WebhookRequest(principal, type, arguments, url, secret, Cursor(p), OptionalLong(p, "maxAgeMs"), Ttl(p)), ct);
    }

    private async ValueTask<JsonNode?> UnsubscribeAsync(JsonRpcRequest request, CancellationToken ct)
    {
        var p = Params(request);
        var (type, arguments) = Subscription(p);
        var delivery = p["delivery"] as JsonObject ?? throw EventErrors.InvalidParams("delivery.url is required.");
        await webhooks.UnsubscribeAsync(Principal(request), type, arguments, CallbackUrl(delivery));
        return new JsonObject { ["resultType"] = "complete" };
    }

    private static Task SendAsync(ModelContextProtocol.Protocol.ITransport transport, string method, JsonNode? subscriptionId, JsonObject body, CancellationToken ct)
    {
        body["_meta"] = new JsonObject { [MetaKeys.SubscriptionId] = subscriptionId?.DeepClone() };
        return transport.SendMessageAsync(new JsonRpcNotification { Method = method, Params = body }, ct);
    }

    private string Principal(JsonRpcRequest request)
    {
        if (request.Context?.User?.Identity is { IsAuthenticated: true } identity)
        {
            return identity.Name ?? identity.AuthenticationType ?? "authenticated";
        }
        if (_options.Webhooks.AllowAnonymous && environment.IsDevelopment())
        {
            return "anonymous";
        }
        throw EventErrors.Forbidden("Webhook subscriptions need an authenticated caller: send the X-Api-Key header.");
    }

    private Uri CallbackUrl(JsonObject delivery)
    {
        var raw = OptionalString(delivery, "url") ?? throw EventErrors.InvalidParams("delivery.url is required.");
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var url) || !string.IsNullOrEmpty(url.UserInfo)
            || !(url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && _options.Webhooks.AllowInsecureHttp)))
        {
            throw EventErrors.InvalidParams("delivery.url must be an absolute https:// URL.");
        }
        return url;
    }

    private TimeSpan Ttl(JsonObject p)
    {
        var max = TimeSpan.FromMinutes(_options.Webhooks.MaxTtlMinutes);
        if (!p.TryGetPropertyValue("ttlMs", out var node))
        {
            return TimeSpan.FromMinutes(_options.Webhooks.DefaultTtlMinutes);
        }
        if (node is null)
        {
            // No expiry was asked for; subscriptions live in memory, so the grant stays finite.
            return max;
        }
        var ms = OptionalLong(p, "ttlMs")!.Value;
        if (ms <= 0)
        {
            throw EventErrors.InvalidParams("ttlMs must be positive, or null for the longest TTL the server grants.");
        }
        var requested = TimeSpan.FromMilliseconds(Math.Min(ms, max.TotalMilliseconds));
        var min = TimeSpan.FromMinutes(_options.Webhooks.MinTtlMinutes);
        return requested < min ? min : requested;
    }

    private (SocialEventType Type, SocialEventArguments Arguments) Subscription(JsonObject p)
    {
        var name = OptionalString(p, "name") ?? throw EventErrors.InvalidParams("name is required.");
        var type = SocialEventTypes.Find(name);
        return (type, SocialEventTypes.ParseArguments(p["arguments"], source.ProviderIds));
    }

    private static JsonObject Params(JsonRpcRequest request) =>
        request.Params as JsonObject ?? throw EventErrors.InvalidParams("params must be an object.");

    private static string? Cursor(JsonObject p) => OptionalString(p, "cursor");

    private static string? OptionalString(JsonObject obj, string key) => obj[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => throw EventErrors.InvalidParams($"{key} must be a string."),
    };

    private static long? OptionalLong(JsonObject obj, string key) => obj[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<long>(out var l) => l,
        JsonValue v when v.TryGetValue<double>(out var d) && d == Math.Floor(d) && Math.Abs(d) < long.MaxValue => (long)d,
        _ => throw EventErrors.InvalidParams($"{key} must be an integer."),
    };

    private static int? OptionalInt(JsonObject obj, string key) =>
        OptionalLong(obj, key) is { } l ? (int)Math.Clamp(l, int.MinValue, int.MaxValue) : null;
}
