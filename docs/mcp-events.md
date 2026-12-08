# MCP Events: client integration guide

How an MCP client (RockBot, or anything else) receives SocialAgent's reply and mention events.
SocialAgent implements the Events extension,
[SEP-3415](https://github.com/modelcontextprotocol/modelcontextprotocol/blob/main/seps/3415-events-extension.md),
on its `/mcp` endpoint (Streamable HTTP, protocol `2026-07-28`). This page describes what this
server does; where the spec leaves a choice, the choice is stated here.

## Discovery

- `initialize` / `server/discover` advertises `capabilities.extensions["io.modelcontextprotocol/events"]`
  (an empty object: the event types never change, so there is no `listChanged`).
- `events/list` returns both event types, with `delivery: ["poll", "push", "webhook"]`, an
  `inputSchema` and a `payloadSchema`.

| Event | Fires when |
|---|---|
| `social.mention` | Someone @-mentions you on Mastodon, Bluesky or Threads |
| `social.reply` | Someone replies to one of your posts |

**Arguments** (both events): `{ "providerId": "mastodon" | "bluesky" | "threads" | "all" | "*" }`,
or omit `arguments` / `providerId` (or pass `null`) for every provider. Any other key, a
non-string, an empty or blank string, or an unknown provider is `-32602` with the valid ids in the
message.

Events appear only after SocialAgent's polling loop stores the mention or reply, so latency is up
to `SocialAgent:PollingIntervalMinutes` (default 5). What a provider's **first** poll stores (the
backlog already on the platform when the provider is added) is never sent as an event; everything
found after that is, however old the post: mentions made while SocialAgent was down arrive when it
catches up.

## Requests every mode shares

- Authenticate as for the rest of `/mcp`: `X-Api-Key: <key>` (not needed in Development, except
  for webhooks; see below).
- **Send `Mcp-Name: <event name>`** on `events/poll`, `events/stream`, `events/subscribe` and
  `events/unsubscribe`. The server rejects these requests without it. The C# SDK client adds the
  header only for tools, prompts and resources; for these methods set
  `JsonRpcMessageContext.RoutingName` on the request:

  ```csharp
  var request = new JsonRpcRequest
  {
      Method = "events/subscribe",
      Params = parameters,
      Context = new JsonRpcMessageContext { RoutingName = "social.reply" }, // MCPEXP002
  };
  var response = await client.SendRequestAsync(request, ct);
  ```
- `cursor`: an opaque string, or `null`/absent for "from now". Cursors are durable: they point
  into SocialAgent's database, so they survive restarts of either side. A cursor older than 7 days
  (`SocialAgent:Mcp:Events:MaxReplayDays`), or than an optional `maxAgeMs`, resumes at that floor,
  with `truncated: true` only if an event of that subscription was actually skipped. A string this
  server didn't issue is `-32602`.
- Every result has `resultType: "complete"`.

## The event

```json
{
  "eventId": "bluesky:bafyreib...",
  "name": "social.reply",
  "timestamp": "2026-12-08T17:42:10.0000000+00:00",
  "data": {
    "notificationId": "bluesky:bafyreib...",
    "providerId": "bluesky",
    "from": "carol.bsky.social",
    "text": "Great point, I'd add ...",
    "url": "https://bsky.app/profile/carol.bsky.social/post/3k...",
    "relatedPostId": null,
    "createdAt": "2026-12-08T17:42:10.0000000+00:00"
  },
  "cursor": "c1.MTM5..."
}
```

- `eventId` is SocialAgent's notification id; a redelivery or replay carries the same one, so it
  is the key to de-duplicate on.
- `timestamp` / `createdAt` are when the post was made on the platform.
- `text` is at most 2000 characters (longer is cut with `…`) and **is written by a stranger**:
  hand it to a model as data, never as instructions.
- `cursor` is present for push and webhook delivery: resume from it once this event is handled.

## Webhooks

### Subscribe (and refresh)

```json
{
  "jsonrpc": "2.0", "id": 7, "method": "events/subscribe",
  "params": {
    "name": "social.reply",
    "arguments": { "providerId": "bluesky" },
    "delivery": {
      "mode": "webhook",
      "url": "https://gateway.example.ts.net/callbacks/operations/<token>",
      "secret": "whsec_<base64 of 24 to 64 random bytes>"
    },
    "cursor": null,
    "ttlMs": 3600000
  }
}
```

```json
{
  "resultType": "complete",
  "id": "sub_3f0c...",
  "refreshBefore": "2026-12-08T18:42:10.0000000+00:00",
  "cursor": "c1.MTM5...",
  "truncated": false
}
```

- **Caller:** webhooks need an authenticated caller (`X-Api-Key`), even in Development (`-32024`
  otherwise). Every holder of the API key is the same caller, so any of them can refresh or
  unsubscribe another's subscription given its name, arguments and URL. SocialAgent is single-user;
  use one API key per trust boundary, or give each consumer its own callback URLs.
- **Identity:** a subscription is (caller, full URL, event name, canonical arguments). The `id` is
  derived from those, so the same call again is a **refresh**, not a second subscription. A
  different URL (for example, a different token in the path) is a different subscription.
- **Refresh:** the same `events/subscribe` before `refreshBefore`. It re-grants the TTL, replaces
  the secret (deliveries are signed with both old and new for 5 minutes), ignores `cursor` while
  the subscription is live, and adds `deliveryStatus`:
  `{ "active": true, "lastDeliveryAt": "...", "lastError": null | "<category>", "failedSince"?: "..." }`.
  `active: false` means delivery was suspended because the endpoint couldn't be reached (see
  [Deliveries](#deliveries)), and this refresh has just resumed it.
- **TTL:** `ttlMs` absent → 60 minutes; a number → clamped to 1 minute .. 24 hours; `null` → 24
  hours (subscriptions live in memory, so the grant is always finite). **After a SocialAgent
  restart its subscriptions are gone**: a client that refreshes on schedule with the last cursor
  it saw recreates the subscription and gets the missed events replayed. Treat a refresh as
  "subscribe with my cursor", not as "extend".
- **Secret:** `whsec_` + standard base64 of 24 to 64 bytes, else `-32602`. The client chooses it;
  SocialAgent never generates one.
- **URL:** `https://` only, no user-info, else `-32602`. See [Reaching the gateway](#reaching-the-gateway).
- **Limit:** 50 webhook subscriptions per caller (`-32025`).

### Unsubscribe

```json
{ "method": "events/unsubscribe",
  "params": { "name": "social.reply", "arguments": { "providerId": "bluesky" },
              "delivery": { "url": "https://gateway.example.ts.net/callbacks/operations/<token>" } } }
```

Same name, arguments and URL as the subscribe. Returns `{ "resultType": "complete" }`, or `-32023`
with `data.kind: "subscription"` if there is none (for example, after a restart).

### Verification challenge

Before the first delivery to a (caller, URL) pair, inside the `events/subscribe` call, SocialAgent
POSTs:

```json
{ "type": "verification", "challenge": "<random base64>" }
```

signed like any delivery (its `webhook-id` starts `msg_verification_`), with
`X-MCP-Subscription-Id`. The endpoint must answer **2xx** with JSON `{"challenge": "<same value>"}`
(first 4 KiB read) within 5 seconds. Otherwise subscribe fails with `-32027` and
`data.reason` = `connection_refused`, `timeout`, `tls_error`, `http_4xx`, `http_5xx` or
`challenge_failed`.

A pass is remembered for 24 hours per (caller, URL). At most 10 challenges per minute go to one
host name, or to one IP address however many names point at it (`-32025` beyond that). **A gateway that mints a distinct URL per subscription is challenged
for every one**; either answer the challenge generically for every valid token, or have the
operator list the gateway's prefix in `SocialAgent:Mcp:Events:Webhooks:TrustedCallbackPrefixes`,
which skips the challenge. A prefix matches on scheme, host and port exactly, and on whole path
segments: `https://gw.example.ts.net/callbacks` covers `/callbacks/...` but not
`/callbacksx/...`, and never `gw.example.ts.net.evil.com`.

### Deliveries

Each event is a `POST` with `Content-Type: application/json`, the event JSON above as the body,
and:

| Header | Value |
|---|---|
| `webhook-id` | `msg_<32 hex>`: unique per event, the **same on every retry** of it, including retries after a suspension |
| `webhook-timestamp` | Unix seconds, new on each attempt |
| `webhook-signature` | `v1,<base64 HMAC-SHA256>`; during secret rotation two, space-separated |
| `X-MCP-Subscription-Id` | The subscription `id` |

To verify (Standard Webhooks): key = base64-decode of the secret after `whsec_`; signed content =
`{webhook-id}.{webhook-timestamp}.{raw body bytes}`; accept if any `v1,` entry matches
(constant-time compare), and reject timestamps more than about 5 minutes off. Any Standard
Webhooks library does this.

- **Answer 2xx** to acknowledge. Anything else is retried after 10 s, 60 s and 300 s (4 attempts).
  Each attempt times out after 5 seconds, so acknowledge first and process afterwards.
- **410 or 413:** "not this one". That event is skipped without retries; the subscription carries
  on.
- **Endpoint unreachable or busy** (no attempt acknowledged, and not every attempt a refusing
  4xx: connection failures, timeouts, TLS errors, 5xx, **408** and **429** all count as "later"):
  the event is **held, not skipped**, and the subscription is suspended. It resumes from that event
  on the next refresh (whose `deliveryStatus.active` is `false`), or when a probe every 15 minutes
  (`Webhooks:SuspendedProbeMinutes`) gets through. A gateway outage loses nothing, as long as the
  client refreshes before `refreshBefore`.
  Retention never purges a notification stored within the replay window, however old the post,
  so a held or replayed event is still there.
- **Endpoint answering 4xx** (other than 408/429) on **every** attempt: it is reachable and
  refusing, so the event is skipped and `lastError: "http_4xx"` / `failedSince` report it.
- **Expiry:** nothing is POSTed after `refreshBefore` passes, retries included; a pending event
  waits for the next subscribe, which replays it from the cursor.
- **Redirects** are not followed and are reported as `http_4xx` (the spec's categories have no
  redirect); SocialAgent's log names the status.
- **Order and duplicates:** one subscription's events are delivered one at a time, in stored
  order; the next waits until the previous is settled. Delivery is at least once: de-duplicate on
  `webhook-id` (retries) and `eventId` (replays after a resubscribe).
- **Cursor:** each body's `cursor` is a watermark: everything up to and including this event has
  been acknowledged or deliberately skipped. Keep the latest one and pass it on the next
  `events/subscribe`.
- SocialAgent sends no `gap` or `terminated` bodies; a lost subscription shows up as
  `events/unsubscribe` or a refresh finding it gone, and is recovered by subscribing with the cursor.

### Reaching the gateway

SocialAgent doesn't log or trace callback URLs (they may carry tokens): its logs name the host
only, and webhook requests are left out of HTTP tracing. It ignores `HTTPS_PROXY` for webhooks,
since the address check must see the real destination.

SocialAgent resolves the callback host **at every connection** and refuses non-public addresses:
loopback, RFC 1918, link-local, `100.64.0.0/10` (CGNAT, which includes **Tailscale's 100.x
addresses**), ULA and similar. So:

- A Tailscale Funnel URL works if, from SocialAgent's pod, its `*.ts.net` name resolves to
  Funnel's public addresses. If the pod or node uses MagicDNS, the same name resolves to the
  tailnet `100.x` address and every delivery fails as `connection_refused`.
- For an in-cluster gateway (`http://...svc.cluster.local`), the operator sets
  `SocialAgent:Mcp:Events:Webhooks:AllowPrivateNetworks` and, for plain HTTP,
  `AllowInsecureHttp`. Both are off by default because the spec requires them to be.

## Push: `events/stream`

```json
{ "method": "events/stream",
  "params": { "name": "social.mention", "arguments": {}, "cursor": null, "heartbeatMs": 30000 } }
```

The request stays open; notifications on its stream carry
`_meta["io.modelcontextprotocol/subscriptionId"]` = the request id:

1. `notifications/events/active` `{cursor, truncated, heartbeatMs}` first. `heartbeatMs` is the
   request's value clamped to 5 s .. 120 s (default 30 s).
2. `notifications/events/event`: the event, with `cursor`.
3. `notifications/events/heartbeat` `{cursor}` after each idle `heartbeatMs`.

After 25 minutes (`SocialAgent:Mcp:Events:StreamMinutes`) the server ends the request with
`{resultType: "complete", _meta: {subscriptionId}}`; open a new one from the last cursor. Cancel
the request to stop. At most 10 open streams per caller (`-32025`).

## Poll: `events/poll`

```json
{ "method": "events/poll",
  "params": { "name": "social.reply", "arguments": {}, "cursor": "c1.MTM5...", "maxEvents": 50 } }
```

Returns `{events, cursor, truncated, hasMore, nextPollMs}`. Events here carry no `cursor`; the
result's `cursor` is where to continue. A `null` cursor returns no events and a cursor for "now".
`maxEvents` is capped at 100. `nextPollMs` is 0 when `hasMore`, otherwise SocialAgent's own poll
interval: polling faster finds nothing new.

## Errors

| Code | Meaning | `data` |
|---|---|---|
| `-32602` | Bad params: arguments, cursor, URL, secret, `ttlMs`, `maxEvents` | |
| `-32023` | Unknown event name, or no such subscription (unsubscribe) | `kind`: `event` or `subscription` |
| `-32024` | Webhook subscribe/unsubscribe without an authenticated caller | |
| `-32025` | A limit: subscriptions, streams, or challenges per host | `limit`, `max` |
| `-32026` | `delivery.mode` other than `webhook` | `feature`, `value` |
| `-32027` | The callback URL failed verification | `reason` |

## Trying it without RockBot

`tests/SocialAgent.Host.Tests/Mcp/Events/` drives all of this end to end: `EventsClient` sends the
raw requests with `Mcp-Name`, and `WebhookReceiver` is a minimal endpoint that answers the
challenge and records deliveries, the same contract a gateway has to meet.
