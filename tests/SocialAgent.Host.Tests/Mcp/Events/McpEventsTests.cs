#pragma warning disable MCPEXP002 // Mcp-Name for events/* goes through RoutingName, which the SDK marks for evaluation.
using System.Text;
using Microsoft.Extensions.Configuration;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Serilog.Events;
using SocialAgent.Host.Mcp.Events.Webhooks;

namespace SocialAgent.Host.Tests.Mcp.Events;

/// <summary>
/// The MCP Events extension (SEP-3415) through the real host, the SDK client and a real poll:
/// discovery, poll, push (events/stream) and webhooks to a real HTTP receiver.
/// </summary>
[TestClass]
public sealed class McpEventsTests
{
    private const string Mention = "social.mention";
    private const string Reply = "social.reply";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    private static readonly (string, string)[] TestSettings =
    [
        ("SocialAgent:Mcp:Events:Webhooks:AllowInsecureHttp", "true"),
        ("SocialAgent:Mcp:Events:Webhooks:AllowPrivateNetworks", "true"),
        ("SocialAgent:Mcp:Events:Webhooks:RetryDelaysSeconds:0", "0.2"),
        ("SocialAgent:Mcp:Events:Webhooks:RetryDelaysSeconds:1", "0.2"),
        ("SocialAgent:Mcp:Events:Webhooks:RetryDelaysSeconds:2", "0.2"),
        ("SocialAgent:Mcp:Events:MinHeartbeatMs", "100"),
        ("SocialAgent:Mcp:Events:Webhooks:MinTtlMinutes", "0.01"),
    ];

    private static readonly Dictionary<string, string> WithKey = new() { ["X-Api-Key"] = SocialAgentApp.ApiKey };

    private SocialAgentApp _app = null!;

    [TestInitialize]
    public async Task StartAsync()
    {
        _app = new SocialAgentApp(TestSettings);
        // Each provider's first poll is backfill, never events; get it out of the way.
        await _app.PollAsync();
    }

    [TestCleanup]
    public async Task StopAsync() => await _app.DisposeAsync();

    [TestMethod]
    public async Task The_server_advertises_the_extension_and_lists_mention_and_reply()
    {
        await using var client = await _app.ConnectAsync();

        Assert.IsTrue(client.ServerCapabilities.Extensions?.ContainsKey("io.modelcontextprotocol/events"));
        var list = await client.CallAsync("events/list", []);
        var events = list["events"]!.AsArray().Select(e => e!.AsObject()).ToList();

        CollectionAssert.AreEquivalent(new[] { Mention, Reply }, events.Select(e => e["name"]!.GetValue<string>()).ToArray());
        CollectionAssert.AreEqual(new[] { "poll", "push", "webhook" },
            events[0]["delivery"]!.AsArray().Select(d => d!.GetValue<string>()).ToArray());
        Assert.IsNotNull(events[0]["inputSchema"]!["properties"]!["providerId"]);
        Assert.IsNotNull(events[0]["payloadSchema"]);
    }

    [TestMethod]
    public async Task Polling_from_now_returns_only_the_reply_stored_afterwards()
    {
        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("old", "reply"));
        await _app.PollAsync();
        await using var client = await _app.ConnectAsync();

        var first = await client.CallAsync("events/poll", EventsClient.Poll(Reply, cursor: null));
        Assert.IsEmpty(first["events"]!.AsArray(), "a null cursor starts from now");

        _app.Bluesky.SetNotifications(
            _app.Bluesky.Notification("r1", "reply", from: "carol", content: "nice post"),
            _app.Bluesky.Notification("m1", "mention"),
            _app.Bluesky.Notification("l1", "like"));
        await _app.PollAsync();
        var second = await client.CallAsync("events/poll", EventsClient.Poll(Reply, first["cursor"]!.GetValue<string>()));

        var occurrence = second["events"]!.AsArray().Single()!.AsObject();
        Assert.AreEqual("bluesky:r1", occurrence["eventId"]!.GetValue<string>());
        Assert.AreEqual(Reply, occurrence["name"]!.GetValue<string>());
        Assert.AreEqual("carol", occurrence["data"]!["from"]!.GetValue<string>());
        Assert.AreEqual("nice post", occurrence["data"]!["text"]!.GetValue<string>());
        Assert.IsFalse(second["truncated"]!.GetValue<bool>());
        Assert.IsFalse(second["hasMore"]!.GetValue<bool>());
        Assert.IsGreaterThan(0, second["nextPollMs"]!.GetValue<long>());

        var third = await client.CallAsync("events/poll", EventsClient.Poll(Reply, second["cursor"]!.GetValue<string>()));
        Assert.IsEmpty(third["events"]!.AsArray(), "the cursor moved past it");
    }

    [TestMethod]
    public async Task Polling_one_provider_ignores_the_others()
    {
        await using var client = await _app.ConnectAsync();
        var start = await client.CallAsync("events/poll",
            EventsClient.Poll(Mention, null, new JsonObject { ["providerId"] = "mastodon" }));

        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"));
        _app.Mastodon.SetNotifications(_app.Mastodon.Notification("m2", "mention"));
        await _app.PollAsync();
        var result = await client.CallAsync("events/poll",
            EventsClient.Poll(Mention, start["cursor"]!.GetValue<string>(), new JsonObject { ["providerId"] = "mastodon" }));

        Assert.AreEqual("mastodon:m2", result["events"]!.AsArray().Single()!["eventId"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task A_providers_first_poll_is_backfill_but_what_arrives_later_is_news_however_old()
    {
        await using var fresh = new SocialAgentApp(TestSettings);
        await using var client = await fresh.ConnectAsync();
        var start = await client.CallAsync("events/poll", EventsClient.Poll(Mention, null));

        fresh.Bluesky.SetNotifications(fresh.Bluesky.Notification("history", "mention"));
        await fresh.PollAsync();
        var afterFirst = await client.CallAsync("events/poll", EventsClient.Poll(Mention, start["cursor"]!.GetValue<string>()));
        Assert.IsEmpty(afterFirst["events"]!.AsArray(), "the first poll's backlog is not news");

        // Found late (an outage, or a backdated post): still news.
        fresh.Bluesky.SetNotifications(fresh.Bluesky.Notification("late", "mention", createdAt: DateTimeOffset.UtcNow.AddDays(-3)));
        await fresh.PollAsync();
        var afterSecond = await client.CallAsync("events/poll", EventsClient.Poll(Mention, afterFirst["cursor"]!.GetValue<string>()));

        Assert.AreEqual("bluesky:late", afterSecond["events"]!.AsArray().Single()!["eventId"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task A_poll_pages_with_maxEvents_and_hasMore()
    {
        await using var client = await _app.ConnectAsync();
        var start = await client.CallAsync("events/poll", EventsClient.Poll(Reply, null));
        _app.Bluesky.SetNotifications(
            _app.Bluesky.Notification("r1", "reply"), _app.Bluesky.Notification("r2", "reply"), _app.Bluesky.Notification("r3", "reply"));
        await _app.PollAsync();

        var request = EventsClient.Poll(Reply, start["cursor"]!.GetValue<string>());
        request["maxEvents"] = 2;
        var first = await client.CallAsync("events/poll", request);
        Assert.HasCount(2, first["events"]!.AsArray());
        Assert.IsTrue(first["hasMore"]!.GetValue<bool>());
        Assert.AreEqual(0, first["nextPollMs"]!.GetValue<long>());

        var second = await client.CallAsync("events/poll", EventsClient.Poll(Reply, first["cursor"]!.GetValue<string>()));
        Assert.HasCount(1, second["events"]!.AsArray());
        Assert.IsFalse(second["hasMore"]!.GetValue<bool>());
        var ids = first["events"]!.AsArray().Concat(second["events"]!.AsArray()).Select(e => e!["eventId"]!.GetValue<string>());
        CollectionAssert.AreEquivalent(new[] { "bluesky:r1", "bluesky:r2", "bluesky:r3" }, ids.ToArray());
    }

    [TestMethod]
    public async Task A_cursor_past_the_floor_reports_truncation_only_when_it_skipped_an_event()
    {
        await using var client = await _app.ConnectAsync();
        var start = (await client.CallAsync("events/poll", EventsClient.Poll(Reply, null)))["cursor"]!.GetValue<string>();
        var aged = new JsonObject { ["name"] = Reply, ["cursor"] = start, ["maxAgeMs"] = 1 };

        var nothingSkipped = await client.CallAsync("events/poll", aged.DeepClone().AsObject());
        Assert.IsFalse(nothingSkipped["truncated"]!.GetValue<bool>(), "nothing was stored in between");

        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("r1", "reply"));
        await _app.PollAsync();
        await Task.Delay(50);
        var skipped = await client.CallAsync("events/poll", aged.DeepClone().AsObject());

        Assert.IsTrue(skipped["truncated"]!.GetValue<bool>());
        Assert.IsEmpty(skipped["events"]!.AsArray(), "the reply is older than maxAgeMs");
    }

    [TestMethod]
    public async Task Bad_requests_get_the_extensions_errors()
    {
        await using var client = await _app.ConnectAsync();

        var unknown = await client.FailsAsync("events/poll", EventsClient.Poll("social.like", null));
        Assert.AreEqual(-32023, (int)unknown.ErrorCode);

        var cursor = await client.FailsAsync("events/poll", EventsClient.Poll(Mention, "not-a-cursor"));
        Assert.AreEqual(McpErrorCode.InvalidParams, cursor.ErrorCode);

        var provider = await client.FailsAsync("events/poll", EventsClient.Poll(Mention, null, new JsonObject { ["providerId"] = "myspace" }));
        Assert.AreEqual(McpErrorCode.InvalidParams, provider.ErrorCode);
        StringAssert.Contains(provider.Message, "bluesky");

        foreach (var blank in new[] { "", "   " })
        {
            var empty = await client.FailsAsync("events/poll", EventsClient.Poll(Mention, null, new JsonObject { ["providerId"] = blank }));
            Assert.AreEqual(McpErrorCode.InvalidParams, empty.ErrorCode, "a blank providerId must not widen to every provider");
        }
        var star = await client.CallAsync("events/poll", EventsClient.Poll(Mention, null, new JsonObject { ["providerId"] = "*" }));
        Assert.IsNotNull(star["cursor"]);
    }

    [TestMethod]
    public async Task A_stream_says_active_then_pushes_a_new_mention_then_heartbeats()
    {
        await using var client = await _app.ConnectAsync();
        var received = Channel.CreateUnbounded<JsonRpcNotification>();
        // A number, as the SDK client sends by default: the tag must stay a number.
        const long requestId = 424242;
        await using var a = client.RegisterNotificationHandler("notifications/events/active", Collect);
        await using var e = client.RegisterNotificationHandler("notifications/events/event", Collect);
        await using var h = client.RegisterNotificationHandler("notifications/events/heartbeat", Collect);
        using var cancel = new CancellationTokenSource();

        var stream = client.SendRequestAsync(new JsonRpcRequest
        {
            Id = new RequestId(requestId),
            Method = "events/stream",
            Params = new JsonObject { ["name"] = Mention, ["cursor"] = null, ["heartbeatMs"] = 300 },
            Context = new JsonRpcMessageContext { RoutingName = Mention },
        }, cancel.Token);

        var active = await NextAsync();
        Assert.AreEqual("notifications/events/active", active.Method);
        Assert.AreEqual(300, active.Params!["heartbeatMs"]!.GetValue<int>());

        _app.Mastodon.SetNotifications(_app.Mastodon.Notification("m1", "mention", from: "dave"));
        await _app.PollAsync();
        // Heartbeats keep coming, so bound the whole wait, not each read.
        using var deadline = new CancellationTokenSource(Patience);
        JsonRpcNotification next;
        do
        {
            next = await received.Reader.ReadAsync(deadline.Token);
        }
        while (next.Method != "notifications/events/event");
        Assert.AreEqual("mastodon:m1", next.Params!["eventId"]!.GetValue<string>());
        Assert.IsNotNull(next.Params!["cursor"]);

        Assert.AreEqual("notifications/events/heartbeat", (await NextAsync()).Method);

        await cancel.CancelAsync();
        try { await stream; } catch (OperationCanceledException) { }

        ValueTask Collect(JsonRpcNotification n, CancellationToken _)
        {
            if (n.Params?["_meta"]?["io.modelcontextprotocol/subscriptionId"] is JsonValue id
                && id.GetValueKind() == System.Text.Json.JsonValueKind.Number && id.GetValue<long>() == requestId)
            {
                received.Writer.TryWrite(n);
            }
            return ValueTask.CompletedTask;
        }

        async Task<JsonRpcNotification> NextAsync() => await received.Reader.ReadAsync().AsTask().WaitAsync(Patience);
    }

    [TestMethod]
    public async Task A_webhook_is_verified_then_gets_each_new_reply_signed()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var client = await _app.ConnectAsync(headers: WithKey);

        var subscribed = await client.CallAsync("events/subscribe", EventsClient.Subscribe(Reply, receiver.Url));
        var id = subscribed["id"]!.GetValue<string>();
        StringAssert.StartsWith(id, "sub_");
        Assert.IsNotNull(subscribed["refreshBefore"]);
        Assert.HasCount(1, receiver.Verifications, "one challenge before the first delivery");

        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("r1", "reply", from: "erin"), _app.Bluesky.Notification("m1", "mention"));
        await _app.PollAsync();
        var delivery = await receiver.NextAsync();

        Assert.AreEqual("bluesky:r1", delivery.Json["eventId"]!.GetValue<string>());
        Assert.AreEqual("erin", delivery.Json["data"]!["from"]!.GetValue<string>());
        Assert.IsNotNull(delivery.Json["cursor"]);
        Assert.AreEqual(id, delivery.Header("X-MCP-Subscription-Id"));
        StringAssert.StartsWith(delivery.Header("webhook-id"), "msg_");
        var expected = WebhookSignature.Sign(WebhookSignature.ParseSecret(EventsClient.Secret)!, delivery.Header("webhook-id"),
            long.Parse(delivery.Header("webhook-timestamp")), Encoding.UTF8.GetBytes(delivery.Body));
        Assert.AreEqual(expected, delivery.Header("webhook-signature"));
        Assert.IsEmpty(await receiver.ReceiveForAsync(TimeSpan.FromMilliseconds(500)), "the mention isn't a reply");
    }

    [TestMethod]
    public async Task A_refresh_keeps_the_subscription_and_reports_its_delivery_status()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var client = await _app.ConnectAsync(headers: WithKey);
        var first = await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));

        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"));
        await _app.PollAsync();
        await receiver.NextAsync();
        var refresh = await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));

        Assert.AreEqual(first["id"]!.GetValue<string>(), refresh["id"]!.GetValue<string>());
        Assert.HasCount(1, receiver.Verifications, "the URL is already verified");
        var status = refresh["deliveryStatus"]!.AsObject();
        Assert.IsTrue(status["active"]!.GetValue<bool>());
        Assert.IsNotNull(status["lastDeliveryAt"]);
        Assert.IsNull(status["lastError"]);
    }

    [TestMethod]
    public async Task A_failed_delivery_is_retried_with_the_same_webhook_id()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        receiver.Statuses.Enqueue(503);
        await using var client = await _app.ConnectAsync(headers: WithKey);
        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));

        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"));
        await _app.PollAsync();
        var failed = await receiver.NextAsync();
        var retried = await receiver.NextAsync();

        Assert.AreEqual(failed.Header("webhook-id"), retried.Header("webhook-id"));
        Assert.AreEqual("bluesky:m1", retried.Json["eventId"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task A_410_stops_retries_for_that_event()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        receiver.Statuses.Enqueue(410);
        await using var client = await _app.ConnectAsync(headers: WithKey);
        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));

        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"));
        await _app.PollAsync();
        await receiver.NextAsync();

        Assert.IsEmpty(await receiver.ReceiveForAsync(TimeSpan.FromSeconds(1)));
        var status = (await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url)))["deliveryStatus"]!;
        Assert.AreEqual("http_4xx", status["lastError"]!.GetValue<string>());
        Assert.IsNotNull(status["failedSince"]);
    }

    [TestMethod]
    public async Task Resubscribing_with_a_cursor_replays_what_was_missed()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var client = await _app.ConnectAsync(headers: WithKey);
        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));
        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"));
        await _app.PollAsync();
        var cursor = (await receiver.NextAsync()).Json["cursor"]!.GetValue<string>();

        // As if the subscription were lost (a restart) while another mention arrived.
        await client.CallAsync("events/unsubscribe", new JsonObject
        {
            ["name"] = Mention, ["delivery"] = new JsonObject { ["url"] = receiver.Url },
        });
        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"), _app.Bluesky.Notification("m2", "mention"));
        await _app.PollAsync();
        Assert.IsEmpty(await receiver.ReceiveForAsync(TimeSpan.FromMilliseconds(500)), "unsubscribed");

        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url, cursor));

        Assert.AreEqual("bluesky:m2", (await receiver.NextAsync()).Json["eventId"]!.GetValue<string>());
        Assert.IsEmpty(await receiver.ReceiveForAsync(TimeSpan.FromMilliseconds(500)), "m1 is not sent again");
    }

    [TestMethod]
    public async Task An_endpoint_that_fails_the_challenge_is_refused()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        receiver.EchoChallenge = false;
        await using var client = await _app.ConnectAsync(headers: WithKey);

        var error = await client.FailsAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));

        Assert.AreEqual(-32027, (int)error.ErrorCode);
    }

    [TestMethod]
    public async Task Webhooks_need_a_caller_a_good_secret_and_a_permitted_url()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var anonymous = await _app.ConnectAsync();
        Assert.AreEqual(-32024, (int)(await anonymous.FailsAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url))).ErrorCode);

        await using var client = await _app.ConnectAsync(headers: WithKey);
        Assert.AreEqual(McpErrorCode.InvalidParams,
            (await client.FailsAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url, secret: "whsec_dG9vc2hvcnQ="))).ErrorCode);
        Assert.AreEqual(McpErrorCode.InvalidParams,
            (await client.FailsAsync("events/subscribe", EventsClient.Subscribe(Mention, "ftp://example.com/hook"))).ErrorCode);
        Assert.AreEqual(-32023,
            (int)(await client.FailsAsync("events/unsubscribe", new JsonObject { ["name"] = Mention, ["delivery"] = new JsonObject { ["url"] = receiver.Url } })).ErrorCode);
    }

    [TestMethod]
    public async Task An_unreachable_endpoint_holds_the_event_until_a_refresh_resumes_it()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        for (var i = 0; i < 4; i++)
        {
            receiver.Statuses.Enqueue(503); // every attempt: the endpoint is down
        }
        await using var client = await _app.ConnectAsync(headers: WithKey);
        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));

        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"));
        await _app.PollAsync();
        for (var i = 0; i < 4; i++)
        {
            await receiver.NextAsync();
        }
        Assert.IsEmpty(await receiver.ReceiveForAsync(TimeSpan.FromMilliseconds(800)), "suspended, not skipped");

        var refresh = await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));
        Assert.IsFalse(refresh["deliveryStatus"]!["active"]!.GetValue<bool>(), "it was suspended until this refresh");
        Assert.AreEqual("http_5xx", refresh["deliveryStatus"]!["lastError"]!.GetValue<string>());

        Assert.AreEqual("bluesky:m1", (await receiver.NextAsync()).Json["eventId"]!.GetValue<string>(), "the held event, not lost");
        var after = await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));
        Assert.IsTrue(after["deliveryStatus"]!["active"]!.GetValue<bool>());
        Assert.IsNull(after["deliveryStatus"]!["lastError"]);
    }

    [TestMethod]
    public async Task Transient_4xx_answers_hold_the_event_and_its_webhook_id_survives_the_suspension()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        foreach (var status in new[] { 429, 503, 408, 503 })
        {
            receiver.Statuses.Enqueue(status);
        }
        await using var client = await _app.ConnectAsync(headers: WithKey);
        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));

        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"));
        await _app.PollAsync();
        var first = await receiver.NextAsync();
        for (var i = 0; i < 3; i++)
        {
            await receiver.NextAsync();
        }
        Assert.IsEmpty(await receiver.ReceiveForAsync(TimeSpan.FromMilliseconds(800)), "429 and 408 mean later: held, not skipped");

        var refresh = await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));
        Assert.IsFalse(refresh["deliveryStatus"]!["active"]!.GetValue<bool>());
        var resumed = await receiver.NextAsync();

        Assert.AreEqual("bluesky:m1", resumed.Json["eventId"]!.GetValue<string>());
        Assert.AreEqual(first.Header("webhook-id"), resumed.Header("webhook-id"), "the receiver can drop it if it saw it before");
    }

    [TestMethod]
    public async Task No_delivery_is_attempted_after_the_grant_runs_out()
    {
        await using var slowRetries = new SocialAgentApp(
        [
            .. TestSettings.Where(s => !s.Item1.Contains("RetryDelaysSeconds")),
            ("SocialAgent:Mcp:Events:Webhooks:RetryDelaysSeconds:0", "5"),
        ]);
        await slowRetries.PollAsync();
        await using var receiver = await WebhookReceiver.StartAsync();
        receiver.Statuses.Enqueue(503);
        await using var client = await slowRetries.ConnectAsync(headers: WithKey);
        var shortLived = EventsClient.Subscribe(Mention, receiver.Url);
        shortLived["ttlMs"] = 1500;
        await client.CallAsync("events/subscribe", shortLived);

        slowRetries.Bluesky.SetNotifications(slowRetries.Bluesky.Notification("m1", "mention"));
        await slowRetries.PollAsync();
        await receiver.NextAsync();

        Assert.IsEmpty(await receiver.ReceiveForAsync(TimeSpan.FromSeconds(6)), "the retry would land after the grant expired");
        var again = await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));
        Assert.IsNull(again["deliveryStatus"], "the expired subscription is gone, so this is a new one, not a refresh");
    }

    [TestMethod]
    public async Task After_a_secret_rotation_deliveries_carry_both_signatures()
    {
        var newSecret = "whsec_" + Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var client = await _app.ConnectAsync(headers: WithKey);
        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url));
        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url, secret: newSecret));

        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"));
        await _app.PollAsync();
        var delivery = await receiver.NextAsync();

        var signatures = delivery.Header("webhook-signature").Split(' ');
        string Sign(string secret) => WebhookSignature.Sign(WebhookSignature.ParseSecret(secret)!, delivery.Header("webhook-id"),
            long.Parse(delivery.Header("webhook-timestamp")), Encoding.UTF8.GetBytes(delivery.Body));
        CollectionAssert.AreEqual(new[] { Sign(newSecret), Sign(EventsClient.Secret) }, signatures);
    }

    [TestMethod]
    public async Task Ttls_are_granted_within_bounds()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var client = await _app.ConnectAsync(headers: WithKey);

        DateTimeOffset RefreshBefore(JsonObject result) => DateTimeOffset.Parse(result["refreshBefore"]!.GetValue<string>());
        var byDefault = EventsClient.Subscribe(Mention, receiver.Url);
        Assert.AreEqual(60, (RefreshBefore(await client.CallAsync("events/subscribe", byDefault)) - DateTimeOffset.UtcNow).TotalMinutes, 1);

        var forever = EventsClient.Subscribe(Mention, receiver.Url);
        forever["ttlMs"] = null;
        Assert.AreEqual(24, (RefreshBefore(await client.CallAsync("events/subscribe", forever)) - DateTimeOffset.UtcNow).TotalHours, 0.1, "finite even when asked for none");

        var tooLong = EventsClient.Subscribe(Mention, receiver.Url);
        tooLong["ttlMs"] = 30L * 24 * 3600 * 1000;
        Assert.AreEqual(24, (RefreshBefore(await client.CallAsync("events/subscribe", tooLong)) - DateTimeOffset.UtcNow).TotalHours, 0.1);

        var zero = EventsClient.Subscribe(Mention, receiver.Url);
        zero["ttlMs"] = 0;
        Assert.AreEqual(McpErrorCode.InvalidParams, (await client.FailsAsync("events/subscribe", zero)).ErrorCode);
    }

    [TestMethod]
    public async Task An_expired_subscription_is_gone()
    {
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var client = await _app.ConnectAsync(headers: WithKey);
        var shortLived = EventsClient.Subscribe(Mention, receiver.Url);
        shortLived["ttlMs"] = 700;
        await client.CallAsync("events/subscribe", shortLived);

        await Task.Delay(TimeSpan.FromSeconds(2));
        _app.Bluesky.SetNotifications(_app.Bluesky.Notification("m1", "mention"));
        await _app.PollAsync();

        Assert.IsEmpty(await receiver.ReceiveForAsync(TimeSpan.FromMilliseconds(500)));
        var error = await client.FailsAsync("events/unsubscribe", new JsonObject
        {
            ["name"] = Mention, ["delivery"] = new JsonObject { ["url"] = receiver.Url },
        });
        Assert.AreEqual(-32023, (int)error.ErrorCode);
    }

    [TestMethod]
    public async Task Challenges_to_one_host_are_rate_limited()
    {
        await using var limited = new SocialAgentApp([.. TestSettings, ("SocialAgent:Mcp:Events:Webhooks:VerificationsPerHostPerMinute", "2")]);
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var client = await limited.ConnectAsync(headers: WithKey);

        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url + "?n=1"));
        await client.CallAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url + "?n=2"));
        var third = await client.FailsAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url + "?n=3"));

        Assert.AreEqual(-32025, (int)third.ErrorCode);
        Assert.HasCount(2, receiver.Verifications);
    }

    [TestMethod]
    public async Task A_client_hanging_up_on_a_stream_is_neither_a_warning_nor_an_error()
    {
        await using var client = await _app.ConnectAsync();
        var active = new TaskCompletionSource();
        await using var _ = client.RegisterNotificationHandler("notifications/events/active", (_, _) =>
        {
            active.TrySetResult();
            return ValueTask.CompletedTask;
        });
        using var hangUp = new CancellationTokenSource();
        var stream = client.SendRequestAsync(new JsonRpcRequest
        {
            Method = "events/stream",
            Params = new JsonObject { ["name"] = Mention, ["cursor"] = null },
            Context = new JsonRpcMessageContext { RoutingName = Mention },
        }, hangUp.Token);
        await active.Task.WaitAsync(Patience);
        var before = _app.Logs.Requests("/mcp").Count;

        // How every stream ends that the server doesn't end: RockBot reconnecting, or stopping.
        await hangUp.CancelAsync();
        try { await stream; } catch (OperationCanceledException) { }

        // The stream's own request line; a notifications/cancelled the client sends is a 202.
        var streamRequest = await _app.Logs.WaitForAsync(
            all => _app.Logs.Requests("/mcp").Skip(before).FirstOrDefault(e => LogCapture.Scalar(e, "StatusCode") != "202"),
            Patience);
        Assert.AreEqual(LogEventLevel.Information, streamRequest.Level,
            $"{streamRequest.RenderMessage()}: {streamRequest.Exception?.GetType().Name}");
        Assert.AreEqual("200", LogCapture.Scalar(streamRequest, "StatusCode"), "the stream had already answered 200");
        var noise = _app.Logs.Events.Where(e => e.Level >= LogEventLevel.Warning && e.Exception is OperationCanceledException).ToList();
        Assert.IsEmpty(noise, string.Join("\n", noise.Select(e => e.RenderMessage())));
    }

    [TestMethod]
    public async Task A_stream_ends_when_its_time_is_up_with_a_tagged_result()
    {
        await using var shortStreams = new SocialAgentApp([.. TestSettings, ("SocialAgent:Mcp:Events:StreamMinutes", "0.02")]);
        await using var client = await shortStreams.ConnectAsync();

        var response = await client.SendRequestAsync(new JsonRpcRequest
        {
            Id = new RequestId(7),
            Method = "events/stream",
            Params = new JsonObject { ["name"] = Mention, ["cursor"] = null },
            Context = new JsonRpcMessageContext { RoutingName = Mention },
        }).WaitAsync(Patience);

        Assert.AreEqual("complete", response.Result!["resultType"]!.GetValue<string>());
        Assert.AreEqual(7, response.Result!["_meta"]!["io.modelcontextprotocol/subscriptionId"]!.GetValue<long>());
    }

    [TestMethod]
    public async Task By_default_http_and_loopback_callbacks_are_refused()
    {
        await using var strict = new SocialAgentApp();
        await using var receiver = await WebhookReceiver.StartAsync();
        await using var client = await strict.ConnectAsync(headers: WithKey);

        Assert.AreEqual(McpErrorCode.InvalidParams,
            (await client.FailsAsync("events/subscribe", EventsClient.Subscribe(Mention, receiver.Url))).ErrorCode, "http");
        var loopback = await client.FailsAsync("events/subscribe", EventsClient.Subscribe(Mention, "https://127.0.0.1:1/hook"));
        Assert.AreEqual(-32027, (int)loopback.ErrorCode, "loopback is never dialled");
    }
}

[TestClass]
public sealed class WebhookSecurityTests
{
    [TestMethod]
    public void Configured_retry_delays_replace_the_defaults()
    {
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["RetryDelaysSeconds:0"] = "1", ["RetryDelaysSeconds:1"] = "2" })
            .Build();
        var options = new SocialAgent.Host.Mcp.Events.WebhookOptions();
        configured.Bind(options);

        CollectionAssert.AreEqual(new[] { 1d, 2d }, options.EffectiveRetryDelaysSeconds);
        CollectionAssert.AreEqual(new[] { 10d, 60d, 300d }, new SocialAgent.Host.Mcp.Events.WebhookOptions().EffectiveRetryDelaysSeconds);
    }

    [TestMethod]
    public void Signatures_match_the_standard_webhooks_test_vector()
    {
        var key = WebhookSignature.ParseSecret("whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw")!;
        var signature = WebhookSignature.Sign(key, "msg_p5jXN8AQM9LWM0D4loKWxJek", 1614265330,
            Encoding.UTF8.GetBytes("{\"test\": 2432232314}"));

        Assert.AreEqual("v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=", signature);
    }

    [TestMethod]
    [DataRow("whsec_dG9vc2hvcnQ=", DisplayName = "under 24 bytes")]
    [DataRow("MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw", DisplayName = "no prefix")]
    [DataRow("whsec_not base64!", DisplayName = "not base64")]
    public void Secrets_that_are_not_whsec_24_to_64_bytes_are_rejected(string secret) =>
        Assert.IsNull(WebhookSignature.ParseSecret(secret));

    [TestMethod]
    [DataRow("127.0.0.1")]
    [DataRow("10.1.2.3")]
    [DataRow("172.20.0.1")]
    [DataRow("192.168.1.1")]
    [DataRow("100.100.1.1")]
    [DataRow("169.254.169.254")]
    [DataRow("::1")]
    [DataRow("fe80::1")]
    [DataRow("fd00::1")]
    [DataRow("::ffff:10.0.0.1")]
    public void Non_global_addresses_are_blocked(string address) =>
        Assert.IsFalse(CallbackAddressGuard.IsGlobal(System.Net.IPAddress.Parse(address)));

    [TestMethod]
    [DataRow("https://gw.example.ts.net/", "https://gw.example.ts.net/callbacks/x", true)]
    [DataRow("https://gw.example.ts.net", "https://gw.example.ts.net/callbacks/x", true)]
    [DataRow("https://gw.example.ts.net/callbacks", "https://gw.example.ts.net/callbacks/x", true)]
    [DataRow("https://gw.example.ts.net/callbacks", "https://gw.example.ts.net/callbacksevil/x", false)]
    [DataRow("https://gw.example.ts.net", "https://gw.example.ts.net.evil.com/x", false)]
    [DataRow("https://gw.example.ts.net", "https://gw.example.ts.net:8443/x", false)]
    [DataRow("https://gw.example.ts.net", "http://gw.example.ts.net/x", false)]
    public void Trusted_prefixes_match_whole_hosts_and_path_segments(string prefix, string url, bool trusted) =>
        Assert.AreEqual(trusted, WebhookSubscriptions.IsTrusted(new Uri(url), [prefix]));

    [TestMethod]
    public void Nat64_addresses_are_judged_by_the_ipv4_address_inside()
    {
        Assert.IsFalse(CallbackAddressGuard.IsGlobal(System.Net.IPAddress.Parse("64:ff9b::a00:1")), "10.0.0.1");
        Assert.IsTrue(CallbackAddressGuard.IsGlobal(System.Net.IPAddress.Parse("64:ff9b::808:808")), "8.8.8.8");
    }

    [TestMethod]
    public void Long_text_is_cut_without_splitting_an_emoji()
    {
        var text = new string('a', SocialAgent.Host.Mcp.Events.SocialEventTypes.MaxTextLength - 1) + "😀 and more";

        var cut = SocialAgent.Host.Mcp.Events.SocialEventTypes.Truncate(text)!;

        Assert.AreEqual(new string('a', SocialAgent.Host.Mcp.Events.SocialEventTypes.MaxTextLength - 1) + "…", cut);
    }

    [TestMethod]
    [DataRow("8.8.8.8")]
    [DataRow("172.32.0.1")]
    [DataRow("2606:4700::1111")]
    public void Global_addresses_are_allowed(string address) =>
        Assert.IsTrue(CallbackAddressGuard.IsGlobal(System.Net.IPAddress.Parse(address)));
}
