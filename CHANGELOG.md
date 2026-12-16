# Changelog

All notable changes to SocialAgent are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and this project
adheres to [Semantic Versioning](https://semver.org/).

## [1.7.2] - 2026-12-16

### Fixed
- Bluesky notifications stopped being stored. A reply whose record `createdAt` carried a non-UTC
  offset (`+01:00`, as written by the replier's client) made PostgreSQL reject the whole batch, and
  because the poll state only advances after a successful save, every later poll fetched the same
  batch and failed again. Replies, mentions, likes and follows on Bluesky were all missing from
  then on, while post engagement counts kept updating. The Bluesky provider now converts these
  timestamps to UTC, and on PostgreSQL every `DateTimeOffset` is written at offset zero, so no
  provider's timestamp can stop storage again. The first poll after upgrading picks up everything
  missed since the last successful one.

## [1.7.1] - 2026-12-08

### Fixed
- A client hanging up is no longer logged as a failure. Ending an `events/stream` or
  `subscriptions/listen` request by disconnecting (how RockBot reconnects) logged an `ERR ...
  responded 500` request line and an MCP SDK warning with a stack trace. The request line now shows
  the status already sent (200 for a stream, 499 if nothing was sent) at Information, and the SDK's
  warning about a request cancelled by its caller is dropped. Cancellations caused by a timeout are
  still logged.

## [1.7.0] - 2026-12-08

### Added
- **MCP Events extension** (SEP-3415, `io.modelcontextprotocol/events`): `social.mention` and
  `social.reply`, each optionally for one `providerId`, fire once per new mention or reply. All
  three delivery modes: `events/poll`, `events/stream` (push with heartbeats) and webhooks
  (`events/subscribe` / `events/unsubscribe`) with Standard Webhooks signatures, a verification
  challenge before the first delivery, HTTPS-only public callback addresses checked at connect
  time, retries with a stable `webhook-id`, and `deliveryStatus` on refresh. An unreachable
  endpoint suspends the subscription and holds the event until a refresh or a probe, so nothing is
  lost. Cursors are durable, so a client that comes back with its cursor after a restart gets what
  it missed (up to `SocialAgent:Mcp:Events:MaxReplayDays`, default 7). Client guide:
  `docs/mcp-events.md`.
- `SocialNotification.StoredAt` and `IsBackfill` (migration `AddNotificationEventFields`, both
  dialects; existing rows take their `CreatedAt` and are marked backfill). `StoredAt` is when
  SocialAgent stored the row, never moving backwards; event cursors follow it. `IsBackfill` marks
  what a provider's first poll stored, which is never sent as an event.

### Changed
- Mastodon: a mention whose status replies to one of your own posts is stored as a `reply`, as
  Bluesky and Threads already report them. "Mentions" everywhere still includes replies.
- Retention: a notification is purged only once it is older than `RetentionDays` and was also
  stored longer ago than both that and `Mcp:Events:MaxReplayDays`, so an old post found recently
  stays replayable.

## [1.6.0] - 2026-11-26

### Added
- **MCP endpoint at `/mcp`** (#10): Streamable HTTP, stateless, protocol 2026-07-28, behind the
  same API key as `/a2a`. Seven read-only tools mirror the A2A skills: `get_engagement_summary`,
  `get_top_posts`, `get_recent_mentions`, `get_follower_insights`, `compare_platforms`,
  `get_unread_notifications`, `get_provider_status`. Each returns a summary line plus compact JSON
  as text, and the same object as `structuredContent` with an output schema. `providerId` is
  resolved exactly as for the A2A skills.
- **Resources with push updates**: `social://providers`, `social://mentions`,
  `social://mentions/{providerId}`, `social://notifications/unread` and
  `social://posts/{providerId}/{postId}`, each with a `marker`. Clients that support
  `subscriptions/listen` get `notifications/resources/updated` when a poll stores something that
  changes a watched resource, so "tell me when someone replies on Bluesky" is a watch on
  `social://mentions/bluesky` instead of polling a skill.
- A `since` that isn't a timestamp is asked about once (MRTR input request) on clients that
  support it; others get the default window and a notice.
- An MCP Apps card (`ui://socialagent/mentions.html`) for `get_recent_mentions`.
- Notifications store a link to their post (`url`; new migration `AddNotificationUrl` for both
  databases). Rows already stored pick it up the next time a poll sees them.
- The `recent-mentions` skill takes an optional `since`.
- The agent card mentions the MCP endpoint.

### Fixed
- **Replies were missing from recent mentions.** Bluesky and Threads report a reply as type
  `reply`, but recent mentions filtered on `mention` only. Mentions now means both, for the A2A
  skill and the MCP tool and resources.
- The poll log said "Stored N notifications" for the whole fetched batch, most of it already
  stored. It now counts only new rows.

### Changed
- The A2A skills and the MCP tools share one query layer (`SocialQueries`). A2A output is unchanged.
- `ISocialDataRepository.UpsertPostsAsync` and `UpsertNotificationsAsync` report what changed
  (`PostUpsertResult`, `NotificationUpsertResult`).

## [1.5.5] - 2026-11-25

### Fixed
- **An unrecognised `providerId` silently returned an empty result** (#9). The repository filters
  by exact, case-sensitive id, so `"Mastodon"`, `"all"` or `"mastodon,bluesky"` matched nothing and
  the skill answered `[]`, which read as "no mentions". RockBot had concluded from it that combined
  multi-provider requests fail, and was querying one provider at a time.

- Skill parameters (`providerId`, `count`, `since`) sent on the A2A request envelope's metadata
  were dropped; only the message metadata was read. So an envelope `providerId` silently widened
  the query to every provider. Both are now read, as the skill id already was, and message keys win.

### Changed
- `providerId` is resolved before any query (`ProviderSelection`), against the **known**
  providers: the enabled ones, plus any provider that still has stored posts or notifications.
  The second group covers a provider that has been disabled but whose history hasn't aged out.
  - It is matched case-insensitively.
  - Absent, JSON null, `all` or `*` means every provider.
  - A comma-separated string, or a JSON array of strings, means every provider when it names all
    the known ones, and that one provider when it names one. Any other subset is an error, because
    the repository filters a single provider. So a list naming only the enabled providers is never
    widened to include a disabled one's stored rows.
  - Every id in a list is checked, even next to `all`, so a typo is never ignored.
  - Any other value is rejected, including a number, an object or an array holding non-strings.
    Nothing is queried. Previously a non-string value was read as absent, meaning every provider.
- A rejected request answers with a JSON object, `{"error": "...", "validProviderIds": [...]}`, so
  callers can tell it from skill output without parsing English.
- The agent card describes `providerId` the same way on every skill that takes it, and says
  directly that one call covers every provider.
- The dispatch log line records the resolved provider (`provider=all` or `provider=mastodon`).
  Rejected requests log at Information as `Rejected skill ...`.

## [1.5.4] - 2026-11-25

### Fixed
- **Most skills failed on the SQLite dev database** (#8). EF Core cannot translate `DateTimeOffset`
  comparisons or `ORDER BY` on SQLite, where it stores them as TEXT. So every `since` filter,
  every newest-first query and the retention purge threw: `recent-mentions`, `top-posts` and the
  others answered "Error executing skill". PostgreSQL (production) was never affected.
  - On SQLite only, every `DateTimeOffset` column is now stored as **UTC ticks**
    (`UtcTicksDateTimeOffsetConverter`). Queries compare and order by instant. Values read back
    at offset zero, which is what PostgreSQL's `timestamptz` returns.
  - EF's built-in `DateTimeOffsetToBinaryConverter` was rejected: it packs the local clock time,
    so values in different offsets would sort by wall-clock time rather than by when they happened.
  - Two SQLite migrations, `StoreDateTimeOffsetAsUtcTicks` (column types) and
    `ConvertDateTimeOffsetTextToUtcTicks` (data), convert an existing dev database in place,
    keeping every value's instant to the tick. Both are reversible. The PostgreSQL model and
    migrations are unchanged.

## [1.5.3] - 2026-11-25

### Changed
- **A2A SDK 1.0.0-preview2 → 1.0.0-preview4** and **Microsoft Agent Framework A2A hosting
  1.3.0-preview → 1.28.0-preview** (Agent Framework 1.28 itself requires A2A preview4). No code
  changes were needed. Wire behaviour was compared against 1.5.2 by sending the same `SendMessage`
  requests to a local host built from each version: JSON-RPC responses are unchanged. Two
  differences are visible to clients:
  - HTTP+JSON binding responses (`/a2a/message:send` etc.) are now `application/a2a+json`, the
    A2A 1.0 media type, instead of `application/json`. The JSON-RPC binding (`POST /a2a`, which
    RockBot uses) still answers `application/json`.
  - The agent card now carries `ETag` and `Cache-Control: public, max-age=3600` headers.
- Patch updates on the .NET 10 line: EF Core, Microsoft.Extensions.* and health checks 10.0.15,
  Npgsql EF and Npgsql.OpenTelemetry 10.0.4, Http.Resilience 10.11.1, OpenTelemetry 1.21.0,
  Microsoft.NET.Test.Sdk 18.12.0, MSTest 4.5.3. The 11.0 packages (EF Core 11, Npgsql EF 11) target
  `net11.0` only, so they wait until the project moves off .NET 10 LTS.

### Fixed
- The agent card always declares `capabilities` (`streaming: false`, `pushNotifications: false`).
  The A2A 1.0 card schema requires the property, and SDK preview4 omits it when it is unset.

## [1.5.2] - 2026-09-22

### Fixed
- **Bluesky still stopped working two hours after start.** The 1.5.0 session recovery refreshed
  only on HTTP 401, but Bluesky reports a lapsed or rejected access token as **400** with an XRPC
  error of `ExpiredToken` or `InvalidToken`. The recovery therefore never ran: 1.5.1 in production
  failed every Bluesky poll from exactly 2h00m after the pod started, as 1.3.4 had. The unit tests
  had simulated a 401, so they confirmed the assumption rather than Bluesky's behaviour.
  - The provider now refreshes **ahead of expiry**, reading the access token's own `exp` claim and
    renewing within five minutes of it, so the normal path no longer depends on recognising an
    error response at all.
  - As a fallback it also refreshes and retries on 401, or on 400 whose XRPC error is
    `ExpiredToken` or `InvalidToken`. Other 400s are real request errors and still fail.
  - Verified against bsky.social with the production account: access tokens carry `exp` with a
    120-minute lifetime; `refreshSession` called as the provider calls it returns 200 with every
    field the provider needs, and the new token is accepted.
- Bluesky errors now carry the XRPC error name and message (for example
  `app.bsky.actor.getProfile returned 400 InvalidRequest: ...`). A bare "400 (Bad Request)" is
  what hid this bug in the logs.

## [1.5.1] - 2026-09-22

### Fixed
- **Post engagement was frozen at whatever it was when the post was first seen.** The polling
  loop asked providers only for posts newer than the last poll, so each post was fetched once —
  usually minutes after publishing — and its likes, reposts and replies were never updated again.
  In production every Mastodon row's `LastUpdated` equalled the day it was posted, and a post
  showing 0 likes stored had 1 live. This affected every provider, not just Mastodon. Posts are
  now re-fetched across a trailing window on every poll, and the upsert refreshes their counts.
  Notifications still fetch only since the last poll; they carry no engagement to refresh.

### Added
- `SocialAgent:EngagementRefreshDays` (default `7`) sets that window. If the last poll is older
  than the window — after an outage — the fetch reaches back to the last poll instead, so no gap
  is skipped. `0` restores the previous incremental-only behaviour.

### Changed
- `ISocialDataRepository.UpsertPostsAsync` returns the number of newly inserted posts, so
  "Stored N new posts" is still only logged for genuinely new posts now that every poll
  re-fetches the window. Refreshes are logged at Debug.

## [1.5.0] - 2026-09-18

### Fixed
- **The build was failing on `main`.** `Microsoft.EntityFrameworkCore.Sqlite` 10.0.5 pulled
  `SQLitePCLRaw.lib.e_sqlite3` 2.1.11, which carries a high-severity advisory
  (GHSA-2m69-gcr7-jv3q); combined with `TreatWarningsAsErrors`, NU1903 broke `dotnet build`
  for four projects. EF Core is now on 10.0.12, which brings SQLitePCLRaw 2.1.12.
- **The container image could not be built.** The Dockerfile never listed
  `SocialAgent.Providers.Threads.csproj` in its restore layer, added in 1.4.0. Restore skipped
  the project and `dotnet publish --no-restore` then failed with NETSDK1004.
- **Bluesky stopped working a couple of hours after every pod start.** The provider cached its
  access JWT forever and never used the refresh JWT it had already parsed, so once the token
  expired every call returned 401 until the pod restarted. Sessions are now refreshed via
  `com.atproto.server.refreshSession` on a 401, falling back to a full login, and the failed
  request is retried.
- **Providers pinned a single `HttpClient` for the process lifetime.** `AddHttpClient<T>`
  registers `T` as transient, so resolving it from a singleton factory captured one instance
  and its message handler forever — defeating handler rotation (stale DNS) and sharing a
  mutable `DefaultRequestHeaders` between the polling loop and A2A request threads, which
  `HttpHeaders` does not support. Providers now take `IHttpClientFactory`, resolve a pooled
  client per call, and set `Authorization` per request.
- **`/health/ready` reported healthy with the database down.** `AddHealthChecks()` had no checks
  registered. Readiness now runs `AddDbContextCheck`; liveness stays a pure process check so a
  database blip does not restart the pod.
- **A transient network error restarted the whole pod.** A request timeout surfaces as
  `TaskCanceledException`, which is an `OperationCanceledException`, and the background services
  filtered their handlers on that type — so a blip talking to Mastodon escaped `ExecuteAsync`
  and the host's default `StopHost` behaviour terminated the process. The running 1.3.4 pod had
  60 restarts from exactly this. The handlers now key off the stopping token instead, so real
  shutdown still propagates while timeouts are logged and polling continues. The same filter is
  corrected in the providers, where it defeated their graceful-degradation paths.
- **Reposts and boosts were recorded as your own posts, inflating every engagement figure.**
  Bluesky's `getAuthorFeed` includes the account's reposts, and a reposted item carries the
  original author and *their* like and repost counts; Mastodon returns a boost as a status with
  empty content and the original author's engagement. In the live database this made two
  reposted posts by other accounts look like own posts with 39,415 and 3 likes. Bluesky now keeps
  only items whose author DID matches the session, and Mastodon passes `exclude_reblogs=true`.
- **Polling silently dropped data.** Each provider fetched one fixed page and filtered `since`
  client-side, so anything beyond that page in a poll interval was lost. All three providers now
  page (Mastodon `max_id`, Bluesky `cursor`, Threads `after`) until they pass the cutoff.
- The agent card reported `1.4.0.0`; it now reports the three-part informational version.
- Bluesky posts recorded the relay's `indexedAt` as `CreatedAt`; the record's authoring
  timestamp is used when present.

### Security
- API keys are compared with `CryptographicOperations.FixedTimeEquals` instead of
  `string.Equals`, so response latency no longer leaks a prefix of the configured key. Repeated
  `X-Api-Key` headers are rejected rather than joined.
- The Threads access token is sent in an `Authorization` header rather than the query string,
  keeping it out of `url.full` on OpenTelemetry spans and out of exception messages. The
  documented query-parameter form remains as a fallback if Meta rejects the header.
- A missing `Authentication:ApiKey` outside Development now fails at startup instead of leaving
  the agent running and rejecting every request.
- The container runs as a non-root user with a read-only root filesystem, dropped capabilities
  and `RuntimeDefault` seccomp.

### Added
- **EF Core migrations** replace `EnsureCreatedAsync` plus hand-written
  `CREATE TABLE IF NOT EXISTS` patching, in `SocialAgent.Data.Migrations.Sqlite` and
  `SocialAgent.Data.Migrations.Npgsql` (EF cannot resolve two providers' migrations from one
  assembly). `DatabaseMigrationService` adopts a pre-1.5.0 database by recording the baseline as
  already applied — see the migration notes below.
- **CI** (`.github/workflows/ci.yml`) builds and tests the solution and builds the container
  image on every push and pull request. Nothing verified this repository before.
- `Microsoft.Extensions.Http.Resilience` standard handlers and a 30s timeout on every provider
  HTTP client, replacing the 100s default that let one unresponsive endpoint stall a poll cycle.
- Provider options are validated with `ValidateOnStart`, so an enabled-but-unconfigured provider
  fails at startup rather than logging on every poll.
- `SocialAgent.TestSupport` with a recording HTTP handler, plus test projects covering the host
  (skill dispatch, API-key auth, migrations) and the new provider HTTP behaviour. Integration
  tests now self-skip without credentials instead of failing.

### Changed
- Mastodon status and bio HTML is converted to plain text via `SocialAgent.Core.Text.HtmlText`
  instead of being stored and returned as raw markup.
- Mastodon caches the account id rather than calling `verify_credentials` on every poll.
- Post and notification upserts do one batched lookup per cycle instead of a `SELECT` per row.
- Engagement summaries and top-engager rankings aggregate in SQL rather than materialising the
  whole retention window in memory. `ISocialDataRepository` gains
  `GetPostEngagementTotalsAsync`, `GetNotificationCountsByTypeAsync` and `GetEngagerTalliesAsync`.
- `SkillRouter` is bounded by a configurable timeout (`LLM:Low:TimeoutSeconds`, default 5s),
  prefers an exact skill-id match, and no longer swallows caller cancellation.
- Agent version bumped from **1.4.0** to **1.5.0**.

### Migration notes
- The first 1.5.0 start adopts the existing database. Migrations mirror the real schema history:
  `InitialCreate` is the 1.3.x schema and `AddProviderTokens` is the table 1.4.0 introduced.
  `DatabaseMigrationService` records each migration whose table already exists as applied, then
  `MigrateAsync` creates anything genuinely missing — so a 1.3.x database (which production is)
  gains `ProviderTokens`, while a 1.4.0 database is left as it is. No existing rows are touched.
- Rehearsed against a restored copy of the production database (2026-09-21 backup, Postgres
  16.12): `InitialCreate` stamped, `AddProviderTokens` applied, all row counts unchanged, and
  skills answered from the upgraded data. **Take a fresh backup immediately before the rollout
  anyway.**
- `AspNetCore.HealthChecks.NpgSql` was removed from `Directory.Packages.props`; it was never
  referenced by any project.
- Rows already stored for reposts and boosts are not rewritten by the upsert; they age out with
  the 30-day retention window, or can be removed directly:
  `DELETE FROM "Posts" WHERE ("ProviderId" = 'bluesky' AND "AuthorHandle" <> (SELECT "Handle" FROM "Profiles" WHERE "ProviderId" = 'bluesky')) OR ("ProviderId" = 'mastodon' AND "Content" = '');`
- The Threads ConfigMap/Secret references in `deploy/k8s/deployment.yaml` are now `optional: true`.
  Threads is disabled and those keys are absent from the deployed ConfigMap and Secret; without
  this the pod would land in `CreateContainerConfigError`.

## [1.4.0] - 2026-05-04

### Added
- **Threads provider** (`SocialAgent.Providers.Threads`) implementing
  `ISocialMediaProvider` against Meta's Threads API. Maps `/v1.0/me`,
  `/v1.0/me/threads`, `/v1.0/me/mentions`, and `/v1.0/me/replies` to the
  standard provider methods. Notifications are synthesized from mentions
  plus replies.
- **Threads long-lived token refresh** via the new
  `ThreadsTokenRefreshService`. Calls
  `GET /refresh_access_token?grant_type=th_refresh_token` ahead of the
  configured `RefreshThresholdDays` (default 7) and persists the new token
  to the database so refreshes survive pod restarts.
- **`ProviderToken` entity** and repository methods
  (`GetProviderTokenAsync`, `UpsertProviderTokenAsync`) for storing
  rotating OAuth bearer tokens.
- New configuration section `SocialAgent:Providers:Threads` (`Enabled`,
  `BaseUrl`, `AccessToken`, `IncludePostInsights`, `RefreshThresholdDays`,
  `RefreshCheckIntervalHours`).
- Kubernetes ConfigMap / Secret / Deployment wiring for the Threads
  provider.
- `docs/providers/threads.md` long-form provider documentation covering
  OAuth scopes, token refresh, and known limitations.

### Changed
- Agent version bumped from **1.3.4** to **1.4.0**; the `/.well-known/agent-card.json`
  now reports `1.4.0`.
- Agent card description updated to mention Threads alongside Mastodon
  and Bluesky.

### Migration notes
- The new `ProviderTokens` table is created automatically by
  `DatabaseMigrationService` on every startup, both for fresh databases
  (via `EnsureCreatedAsync`) and existing PostgreSQL/SQLite databases
  (via an idempotent `CREATE TABLE IF NOT EXISTS` patch). No manual DDL
  is required when rolling out 1.4.0. See
  [`docs/providers/threads.md`](docs/providers/threads.md#database-schema-change)
  for the exact DDL the host runs.
- The `threads_manage_replies` and `threads_manage_insights` OAuth scopes
  require Meta App Review for production tokens. The provider degrades
  gracefully when scopes are missing: affected endpoints log a warning and
  return empty.

## Prior versions

For commits prior to 1.4.0, see `git log`. Notable changes include the
A2A 1.0 migration (#4), data retention service (#3), API key
authentication (#2), and the initial scaffold.
