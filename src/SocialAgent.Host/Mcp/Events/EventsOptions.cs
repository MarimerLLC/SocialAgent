namespace SocialAgent.Host.Mcp.Events;

/// <summary>The <c>SocialAgent:Mcp:Events</c> section: the MCP Events extension (SEP-3415).</summary>
internal sealed class EventsOptions
{
    public const string SectionName = "SocialAgent:Mcp:Events";

    /// <summary>How far back a cursor may replay. An older cursor resumes here with <c>truncated: true</c>.</summary>
    public double MaxReplayDays { get; set; } = 7;

    /// <summary>The most events one <c>events/poll</c> returns.</summary>
    public int MaxEventsPerPoll { get; set; } = 100;

    /// <summary>Heartbeat interval granted to <c>events/stream</c> when the client doesn't ask (spec default 30s).</summary>
    public int DefaultHeartbeatMs { get; set; } = 30_000;

    public int MinHeartbeatMs { get; set; } = 5_000;

    public int MaxHeartbeatMs { get; set; } = 120_000;

    /// <summary>How long one <c>events/stream</c> stays open before the server ends it and the client resumes from its cursor.</summary>
    public double StreamMinutes { get; set; } = 25;

    /// <summary>Open <c>events/stream</c> requests per caller.</summary>
    public int MaxStreamsPerCaller { get; set; } = 10;

    public WebhookOptions Webhooks { get; set; } = new();
}

/// <summary>Webhook delivery (<c>events/subscribe</c>).</summary>
internal sealed class WebhookOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>TTL granted when the client omits <c>ttlMs</c>.</summary>
    public double DefaultTtlMinutes { get; set; } = 60;

    /// <summary>
    /// The longest TTL granted, including for <c>ttlMs: null</c>. Subscriptions live in memory, so a
    /// finite TTL is what makes a client refresh (with its cursor) after a restart.
    /// </summary>
    public double MaxTtlMinutes { get; set; } = 24 * 60;

    public double MinTtlMinutes { get; set; } = 1;

    /// <summary>Webhook subscriptions per caller.</summary>
    public int MaxSubscriptionsPerCaller { get; set; } = 50;

    /// <summary>
    /// Waits before each retry of a failed delivery; the first attempt is immediate. Empty means
    /// <see cref="DefaultRetryDelaysSeconds"/>: the configuration binder appends to an array
    /// property's initial items, so the default can't live in the initializer.
    /// </summary>
    public double[] RetryDelaysSeconds { get; set; } = [];

    public static double[] DefaultRetryDelaysSeconds { get; } = [10, 60, 300];

    public double[] EffectiveRetryDelaysSeconds => RetryDelaysSeconds.Length > 0 ? RetryDelaysSeconds : DefaultRetryDelaysSeconds;

    /// <summary>Per-attempt timeout for a delivery or verification POST.</summary>
    public double TimeoutSeconds { get; set; } = 5;

    /// <summary>How long a verified (caller, URL) pair skips the challenge.</summary>
    public double VerificationCacheHours { get; set; } = 24;

    /// <summary>Verification challenges sent to one host per minute, so the server can't be used to probe one.</summary>
    public int VerificationsPerHostPerMinute { get; set; } = 10;

    /// <summary>
    /// A subscription whose endpoint couldn't be reached holds its next event and is suspended.
    /// It resumes on a refresh, or when a probe this often finds the endpoint back.
    /// </summary>
    public double SuspendedProbeMinutes { get; set; } = 15;

    /// <summary>After a refresh replaces the secret, deliveries are signed with both for this long.</summary>
    public double SecretRotationGraceMinutes { get; set; } = 5;

    /// <summary>URL prefixes the operator trusts: no challenge is sent to them.</summary>
    public string[] TrustedCallbackPrefixes { get; set; } = [];

    /// <summary>Testing only: accept <c>http://</c> callback URLs. The spec requires HTTPS.</summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>
    /// Testing or in-cluster use only: deliver to loopback, private, link-local and other
    /// non-global addresses. Off by default, as the spec requires.
    /// </summary>
    public bool AllowPrivateNetworks { get; set; }

    /// <summary>
    /// Development only: let an unauthenticated caller subscribe. The spec ties every webhook
    /// subscription to an authenticated principal, so this is ignored outside Development.
    /// </summary>
    public bool AllowAnonymous { get; set; }
}
