using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using SocialAgent.Data.Repositories;
using SocialAgent.Host.Services;

namespace SocialAgent.Host.Mcp.Events.Webhooks;

/// <summary>What <c>events/subscribe</c> asked for, validated.</summary>
internal sealed record WebhookRequest(
    string Principal, SocialEventType Type, SocialEventArguments Arguments, Uri Url, byte[] Secret,
    string? Cursor, long? MaxAgeMs, TimeSpan Ttl);

/// <summary>A consistent view of a subscription, for a subscribe or refresh result.</summary>
internal sealed record WebhookSnapshot(
    NotificationPosition Position, DateTimeOffset ExpiresAt, bool Active,
    DateTimeOffset? LastDeliveryAt, string? LastError, DateTimeOffset? FailedSince);

/// <summary>
/// One webhook subscription, delivered to by its own worker, one event at a time. The worker
/// writes its state while refreshes read it, so every field is behind <see cref="_lock"/>.
/// </summary>
internal sealed class WebhookSubscription
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private byte[] _secret;
    private byte[]? _previousSecret;
    private DateTimeOffset _previousSecretUntil;
    private NotificationPosition _position;
    private DateTimeOffset _expiresAt;
    private bool _suspended;
    private DateTimeOffset? _lastDeliveryAt;
    private string? _lastError;
    private DateTimeOffset? _failedSince;
    private int _stopped;
    private (string NotificationId, string WebhookId)? _pending;

    public WebhookSubscription(string id, WebhookRequest request, NotificationPosition position, DateTimeOffset expiresAt)
    {
        Id = id;
        Principal = request.Principal;
        Type = request.Type;
        Arguments = request.Arguments;
        Url = request.Url;
        _secret = request.Secret;
        _position = position;
        _expiresAt = expiresAt;
    }

    public string Id { get; }
    public string Principal { get; }
    public SocialEventType Type { get; }
    public SocialEventArguments Arguments { get; }
    public Uri Url { get; }

    /// <summary>
    /// The watermark: every event up to here is acknowledged or deliberately skipped (410, 413 or
    /// a rejecting endpoint). An event the endpoint couldn't be reached for is never passed.
    /// Deliveries are sequential, so it is also what each event's cursor reports.
    /// </summary>
    public NotificationPosition Position
    {
        get { lock (_lock) { return _position; } }
        set { lock (_lock) { _position = value; } }
    }

    public DateTimeOffset ExpiresAt
    {
        get { lock (_lock) { return _expiresAt; } }
    }

    public bool Suspended
    {
        get { lock (_lock) { return _suspended; } }
    }

    /// <summary>Signals the worker that a poll stored something that may match.</summary>
    public Channel<bool> Wake { get; } = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    /// <summary>Signals a suspended worker that a refresh reactivated it.</summary>
    public Channel<bool> Reactivate { get; } = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });

    public CancellationToken Stopping => _stop.Token;

    public Task Worker { get; set; } = Task.CompletedTask;

    public WebhookSnapshot Snapshot()
    {
        lock (_lock)
        {
            return new WebhookSnapshot(_position, _expiresAt, !_suspended, _lastDeliveryAt, _lastError, _failedSince);
        }
    }

    /// <summary>
    /// A refresh: the new secret signs from now on, the old one alongside it for a grace period,
    /// and a suspended subscription resumes. Returns the state before, as the spec reports it.
    /// </summary>
    public WebhookSnapshot Refresh(byte[] secret, DateTimeOffset expiresAt, DateTimeOffset graceUntil)
    {
        WebhookSnapshot before;
        lock (_lock)
        {
            before = new WebhookSnapshot(_position, expiresAt, !_suspended, _lastDeliveryAt, _lastError, _failedSince);
            if (!CryptographicOperations.FixedTimeEquals(secret, _secret))
            {
                _previousSecret = _secret;
                _previousSecretUntil = graceUntil;
                _secret = secret;
            }
            _expiresAt = expiresAt;
            _suspended = false;
        }
        if (!before.Active)
        {
            Reactivate.Writer.TryWrite(true);
        }
        Wake.Writer.TryWrite(true);
        return before;
    }

    public IReadOnlyList<byte[]> SigningKeys(DateTimeOffset now)
    {
        lock (_lock)
        {
            return _previousSecret is not null && now < _previousSecretUntil ? [_secret, _previousSecret] : [_secret];
        }
    }

    /// <summary>
    /// The webhook-id for <paramref name="notificationId"/>: the pending one if this event is
    /// already in flight (retries, suspension), else a new one.
    /// </summary>
    public string WebhookIdFor(string notificationId)
    {
        lock (_lock)
        {
            if (_pending is not { } pending || pending.NotificationId != notificationId)
            {
                _pending = pending = (notificationId, WebhookSignature.NewMessageId());
            }
            return pending.WebhookId;
        }
    }

    /// <summary>The pending event is done with (skipped); its webhook-id won't be used again.</summary>
    public void Settled()
    {
        lock (_lock)
        {
            _pending = null;
        }
    }

    public void Delivered(DateTimeOffset at)
    {
        lock (_lock)
        {
            _pending = null;
            _lastDeliveryAt = at;
            _lastError = null;
            _failedSince = null;
            // The endpoint is back: a probe that gets through ends a suspension.
            _suspended = false;
        }
    }

    public void Failed(string category, DateTimeOffset at)
    {
        lock (_lock)
        {
            _lastError = category;
            _failedSince ??= at;
        }
    }

    public void Resume()
    {
        lock (_lock)
        {
            _suspended = false;
        }
    }

    public void Suspend()
    {
        lock (_lock)
        {
            _suspended = true;
        }
    }

    /// <summary>Asks the worker to stop. Safe to call more than once, and after the worker has ended.</summary>
    public void Stop()
    {
        if (Volatile.Read(ref _stopped) == 0)
        {
            try
            {
                _stop.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Called once by the worker as it ends.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            _stop.Dispose();
        }
    }
}

/// <summary>How one event's delivery ended.</summary>
internal enum DeliveryOutcome
{
    Delivered,

    /// <summary>The endpoint answered and refused it (410, 413, or a non-transient 4xx on every attempt): move past it.</summary>
    Skipped,

    /// <summary>
    /// Not refused on every attempt, and never acknowledged (unreachable, 5xx, timeouts, 408 or
    /// 429): hold the event and suspend.
    /// </summary>
    Unreachable,

    /// <summary>The grant ran out first: hold the event; the worker removes the subscription.</summary>
    Expired,
}

/// <summary>
/// The webhook subscriptions (<c>events/subscribe</c>), in memory. Every grant has a finite TTL,
/// so after a restart clients refresh with their cursor and the store replays what they missed.
/// </summary>
internal sealed class WebhookSubscriptions(
    SocialEventSource events,
    WebhookSender sender,
    ISocialChanges changes,
    IOptions<EventsOptions> options,
    TimeProvider time,
    ILogger<WebhookSubscriptions> logger) : IHostedService, IAsyncDisposable
{
    private const int PageSize = 20;

    private readonly WebhookOptions _options = options.Value.Webhooks;
    private readonly ConcurrentDictionary<string, WebhookSubscription> _subscriptions = new();
    // Guards adding and removing subscriptions; never held across an await.
    private readonly Lock _sync = new();
    // Guards the verification cache and the challenge rate limits; never held across an await.
    private readonly Lock _verifySync = new();
    private readonly Dictionary<(string Principal, string Url), DateTimeOffset> _verified = [];
    private readonly Dictionary<string, Queue<DateTimeOffset>> _challenges = [];
    private IDisposable? _changes;

    /// <summary>Wakes the workers whose filter matches when a poll stores mentions or replies.</summary>
    private void Listen()
    {
        lock (_sync)
        {
            _changes ??= changes.Subscribe(change =>
            {
                if (change.Kind != SocialChangeKind.Mentions)
                {
                    return;
                }
                foreach (var subscription in _subscriptions.Values)
                {
                    if (subscription.Arguments.ProviderId is null || subscription.Arguments.ProviderId == change.ProviderId)
                    {
                        subscription.Wake.Writer.TryWrite(true);
                    }
                }
            });
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _changes?.Dispose();
        var all = _subscriptions.Values.ToList();
        foreach (var subscription in all)
        {
            subscription.Stop();
        }
        await Task.WhenAll(all.Select(s => s.Worker)).WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    /// <summary>The deterministic id: one subscription per (caller, URL, event, canonical arguments).</summary>
    public static string IdFor(string principal, Uri url, SocialEventType type, SocialEventArguments arguments)
    {
        var key = $"{principal}\n{url.AbsoluteUri}\n{type.Name}\n{arguments.Canonical}";
        return "sub_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
    }

    public async Task<JsonObject> SubscribeAsync(WebhookRequest request, CancellationToken ct)
    {
        var id = IdFor(request.Principal, request.Url, request.Type, request.Arguments);

        WebhookSubscription? expired;
        lock (_sync)
        {
            if (RefreshLocked(id, request, out expired) is { } refreshed)
            {
                return refreshed;
            }
        }
        // Stopped outside the lock: cancelling can run the old worker's continuations inline.
        expired?.Stop();
        lock (_sync)
        {
            CheckLimit(request.Principal);
        }

        // Slow work (the challenge, a database read) runs without any shared lock held, so one
        // slow endpoint doesn't hold up anyone else's subscribe.
        await VerifyAsync(request, id, ct);
        var (position, truncated) = await events.ResolveStartAsync(request.Type, request.Arguments, request.Cursor, request.MaxAgeMs, ct);
        Listen();

        WebhookSubscription subscription;
        lock (_sync)
        {
            if (RefreshLocked(id, request, out expired) is { } refreshed)
            {
                // A concurrent subscribe for the same key won; this one is a refresh of it.
                return refreshed;
            }
            CheckLimit(request.Principal);
            subscription = new WebhookSubscription(id, request, position, time.GetUtcNow() + request.Ttl);
            _subscriptions[id] = subscription;
            subscription.Worker = Task.Run(() => RunAsync(subscription), CancellationToken.None);
        }
        expired?.Stop();
        logger.LogInformation("Webhook subscription {Id} for {Event} to {Host} created", id, request.Type.Name, request.Url.Host);
        return Result(id, subscription.Snapshot(), truncated, status: null);
    }

    public Task UnsubscribeAsync(string principal, SocialEventType type, SocialEventArguments arguments, Uri url)
    {
        var id = IdFor(principal, url, type, arguments);
        WebhookSubscription? subscription;
        lock (_sync)
        {
            _subscriptions.TryRemove(id, out subscription);
        }
        if (subscription is null)
        {
            throw EventErrors.UnknownSubscription();
        }
        subscription.Stop();
        logger.LogInformation("Webhook subscription {Id} removed", id);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Refreshes the live subscription for <paramref name="id"/>, or returns null if there is none.
    /// An expired one is removed here, so the caller creates a fresh one (replaying from its
    /// cursor) instead of extending one whose worker has stopped. Call under <see cref="_sync"/>,
    /// which <see cref="Expire"/> also holds, so the two can't interleave.
    /// </summary>
    /// <param name="expired">An expired subscription this removed; the caller stops it after leaving the lock.</param>
    private JsonObject? RefreshLocked(string id, WebhookRequest request, out WebhookSubscription? expired)
    {
        expired = null;
        if (!_subscriptions.TryGetValue(id, out var live))
        {
            return null;
        }
        var now = time.GetUtcNow();
        if (now >= live.ExpiresAt)
        {
            _subscriptions.TryRemove(new KeyValuePair<string, WebhookSubscription>(id, live));
            expired = live;
            logger.LogInformation("Webhook subscription {Id} expired", id);
            return null;
        }
        // The cursor is ignored while the subscription is live.
        var before = live.Refresh(request.Secret, now + request.Ttl, now.AddMinutes(_options.SecretRotationGraceMinutes));
        if (!before.Active)
        {
            logger.LogInformation("Webhook subscription {Id} reactivated by a refresh", id);
        }
        return Result(id, live.Snapshot(), truncated: false, status: before);
    }

    private void CheckLimit(string principal)
    {
        if (_subscriptions.Values.Count(s => s.Principal == principal) >= _options.MaxSubscriptionsPerCaller)
        {
            throw EventErrors.ResourceExhausted("subscriptions", _options.MaxSubscriptionsPerCaller);
        }
    }

    /// <param name="status">For a refresh, the delivery status before it; null for a new subscription.</param>
    private static JsonObject Result(string id, WebhookSnapshot current, bool truncated, WebhookSnapshot? status)
    {
        var result = new JsonObject
        {
            ["resultType"] = "complete",
            ["id"] = id,
            ["refreshBefore"] = current.ExpiresAt.ToUniversalTime().ToString("O"),
            ["cursor"] = EventCursor.Encode(current.Position),
            ["truncated"] = truncated,
        };
        if (status is not null)
        {
            var delivery = new JsonObject
            {
                // false: delivery was suspended because the endpoint couldn't be reached, and this
                // refresh has just resumed it from the cursor above.
                ["active"] = status.Active,
                ["lastDeliveryAt"] = status.LastDeliveryAt?.ToUniversalTime().ToString("O"),
                ["lastError"] = status.LastError,
            };
            if (status.FailedSince is { } failedSince)
            {
                delivery["failedSince"] = failedSince.ToUniversalTime().ToString("O");
            }
            result["deliveryStatus"] = delivery;
        }
        return result;
    }

    /// <summary>Whether the operator trusts <paramref name="url"/>: same scheme, host and port, and a path under the prefix's.</summary>
    internal static bool IsTrusted(Uri url, IEnumerable<string> prefixes)
    {
        foreach (var raw in prefixes)
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var prefix)
                || !string.Equals(prefix.Scheme, url.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(prefix.IdnHost, url.IdnHost, StringComparison.OrdinalIgnoreCase)
                || prefix.Port != url.Port)
            {
                continue;
            }
            var path = prefix.AbsolutePath;
            if (path.EndsWith('/')
                    ? url.AbsolutePath.StartsWith(path, StringComparison.Ordinal)
                    : url.AbsolutePath == path || url.AbsolutePath.StartsWith(path + "/", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>The challenge, once per (caller, URL) until the cache entry expires, unless the URL is trusted.</summary>
    private async Task VerifyAsync(WebhookRequest request, string id, CancellationToken ct)
    {
        var url = request.Url.AbsoluteUri;
        if (IsTrusted(request.Url, _options.TrustedCallbackPrefixes))
        {
            return;
        }
        var now = time.GetUtcNow();
        lock (_verifySync)
        {
            Prune(now);
            if (_verified.TryGetValue((request.Principal, url), out var until) && until > now)
            {
                return;
            }
        }

        // Limit by host and by every address it resolves to, so many names for one target don't
        // multiply the challenges it gets.
        var host = request.Url.IdnHost;
        IPAddress[] addresses;
        try
        {
            addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (SocketException)
        {
            throw EventErrors.CallbackEndpointError("connection_refused");
        }
        var keys = addresses.Select(a => a.ToString()).Prepend(host.ToLowerInvariant()).Distinct().ToList();
        lock (_verifySync)
        {
            if (keys.Any(k => _challenges.TryGetValue(k, out var recent) && recent.Count >= _options.VerificationsPerHostPerMinute))
            {
                throw EventErrors.ResourceExhausted("verification challenges per host per minute", _options.VerificationsPerHostPerMinute);
            }
            foreach (var key in keys)
            {
                if (!_challenges.TryGetValue(key, out var recent))
                {
                    _challenges[key] = recent = new Queue<DateTimeOffset>();
                }
                recent.Enqueue(now);
            }
        }

        var failure = await sender.VerifyAsync(request.Url, id, request.Secret, addresses, ct);
        if (failure is not null)
        {
            logger.LogWarning("Webhook verification for {Host} failed: {Reason}", host, failure);
            throw EventErrors.CallbackEndpointError(failure);
        }
        lock (_verifySync)
        {
            _verified[(request.Principal, url)] = now.AddHours(_options.VerificationCacheHours);
        }
    }

    /// <summary>Drops expired verifications and challenge counts older than a minute. Call under <see cref="_verifySync"/>.</summary>
    private void Prune(DateTimeOffset now)
    {
        foreach (var expired in _verified.Where(v => v.Value <= now).Select(v => v.Key).ToList())
        {
            _verified.Remove(expired);
        }
        foreach (var (key, recent) in _challenges.ToList())
        {
            while (recent.Count > 0 && recent.Peek() <= now.AddMinutes(-1))
            {
                recent.Dequeue();
            }
            if (recent.Count == 0)
            {
                _challenges.Remove(key);
            }
        }
    }

    private bool Expire(WebhookSubscription subscription)
    {
        if (time.GetUtcNow() < subscription.ExpiresAt)
        {
            return false;
        }
        lock (_sync)
        {
            if (time.GetUtcNow() < subscription.ExpiresAt)
            {
                return false; // refreshed just now
            }
            _subscriptions.TryRemove(new KeyValuePair<string, WebhookSubscription>(subscription.Id, subscription));
        }
        logger.LogInformation("Webhook subscription {Id} expired", subscription.Id);
        return true;
    }

    private async Task RunAsync(WebhookSubscription subscription)
    {
        var ct = subscription.Stopping;
        try
        {
            while (!ct.IsCancellationRequested && !Expire(subscription))
            {
                try
                {
                    if (subscription.Suspended)
                    {
                        // Held until a refresh reactivates it, or a probe finds the endpoint back.
                        await WaitAsync(subscription.Reactivate, TimeSpan.FromMinutes(_options.SuspendedProbeMinutes), subscription, ct);
                        if (subscription.Suspended && time.GetUtcNow() < subscription.ExpiresAt)
                        {
                            logger.LogInformation("Webhook subscription {Id} probing its endpoint", subscription.Id);
                        }
                    }

                    var page = await events.ReadAsync(subscription.Type, subscription.Arguments, subscription.Position, PageSize, ct);
                    var held = false;
                    foreach (var e in page.Events)
                    {
                        var outcome = await DeliverAsync(subscription, e, ct);
                        if (outcome == DeliveryOutcome.Expired)
                        {
                            held = true;
                            break;
                        }
                        if (outcome == DeliveryOutcome.Unreachable)
                        {
                            subscription.Suspend();
                            logger.LogWarning("Webhook subscription {Id} suspended: {Host} unreachable ({Reason}); event {EventId} is held",
                                subscription.Id, subscription.Url.Host, subscription.Snapshot().LastError, e.Notification.Id);
                            held = true;
                            break;
                        }
                        subscription.Position = e.Position;
                    }
                    if (held || page.HasMore)
                    {
                        continue;
                    }
                    if (page.Events.Count == 0)
                    {
                        // The held event is gone (retention): nothing is pending any more.
                        subscription.Resume();
                    }

                    // Sleep until a poll stores something, or it is time to check the expiry.
                    await WaitAsync(subscription.Wake, TimeSpan.FromMinutes(1), subscription, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Webhook subscription {Id} failed to read events; retrying", subscription.Id);
                    await Task.Delay(TimeSpan.FromSeconds(30), time, ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
        }
        finally
        {
            subscription.Dispose();
        }
    }

    /// <summary>Waits for <paramref name="signal"/>, at most <paramref name="limit"/> and never past the expiry.</summary>
    private async Task WaitAsync(Channel<bool> signal, TimeSpan limit, WebhookSubscription subscription, CancellationToken ct)
    {
        var untilExpiry = subscription.ExpiresAt - time.GetUtcNow();
        var wait = untilExpiry < limit ? untilExpiry : limit;
        if (wait <= TimeSpan.Zero)
        {
            return;
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(wait);
        try
        {
            await signal.Reader.ReadAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>One event, retried with backoff, until acknowledged, refused, or found unreachable.</summary>
    private async Task<DeliveryOutcome> DeliverAsync(WebhookSubscription subscription, SocialEvent e, CancellationToken ct)
    {
        // The same webhook-id on every attempt, including after a suspension, so the receiver can
        // drop a duplicate whose acknowledgement was lost.
        var webhookId = subscription.WebhookIdFor(e.Notification.Id);
        var body = Encoding.UTF8.GetBytes(e.ToOccurrence(EventCursor.Encode(e.Position)).ToJsonString());
        var delays = new[] { 0d }.Concat(_options.EffectiveRetryDelaysSeconds).ToArray();
        var allRejected = true;

        for (var attempt = 0; attempt < delays.Length; attempt++)
        {
            // Never POST past the grant: wait for the retry, but stop at the expiry (a refresh
            // during the wait moves it).
            var due = time.GetUtcNow().AddSeconds(delays[attempt]);
            while (true)
            {
                var now = time.GetUtcNow();
                if (now >= subscription.ExpiresAt)
                {
                    return DeliveryOutcome.Expired;
                }
                if (now >= due)
                {
                    break;
                }
                var untilDue = due - now;
                var untilExpiry = subscription.ExpiresAt - now;
                await Task.Delay(untilDue < untilExpiry ? untilDue : untilExpiry, time, ct);
            }

            var result = await sender.PostAsync(subscription.Url, subscription.Id, webhookId, body,
                subscription.SigningKeys(time.GetUtcNow()), ct);
            if (result.Success)
            {
                subscription.Delivered(time.GetUtcNow());
                return DeliveryOutcome.Delivered;
            }
            subscription.Failed(result.Category!, time.GetUtcNow());
            if (result.Permanent)
            {
                // 410 and 413: the receiver doesn't want this one; the subscription carries on.
                logger.LogInformation("Webhook subscription {Id}: event {EventId} refused ({Reason}), not retried",
                    subscription.Id, e.Notification.Id, result.Category);
                subscription.Settled();
                return DeliveryOutcome.Skipped;
            }
            allRejected &= result.Rejected;
        }

        if (allRejected)
        {
            // Reachable, and refusing it every time: holding it would block everything after it.
            logger.LogWarning("Webhook subscription {Id} gave up on event {EventId}: {Reason}",
                subscription.Id, e.Notification.Id, subscription.Snapshot().LastError);
            subscription.Settled();
            return DeliveryOutcome.Skipped;
        }
        return DeliveryOutcome.Unreachable;
    }
}
