# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Build & Test Commands

```bash
# Build
dotnet build SocialAgent.slnx

# Run all tests (integration tests self-skip without provider credentials)
dotnet test SocialAgent.slnx

# Run only unit tests, as CI does
dotnet test SocialAgent.slnx --filter "TestCategory!=Integration"

# Run a single test by fully qualified name
dotnet test SocialAgent.slnx --filter "FullyQualifiedName~AnalyticsServiceTests.GetEngagementSummary_WithPosts_CalculatesAverages"

# Run tests by class
dotnet test SocialAgent.slnx --filter "ClassName~AnalyticsServiceTests"

# Run with verbose output
dotnet test SocialAgent.slnx --verbosity normal

# Add a migration (both dialects must stay in step)
dotnet ef migrations add <Name> --project src/SocialAgent.Data.Migrations.Sqlite --context SocialAgentDbContext
dotnet ef migrations add <Name> --project src/SocialAgent.Data.Migrations.Npgsql --context SocialAgentDbContext
```

## Architecture

SocialAgent is an **A2A-enabled social media monitoring agent** built on .NET 10. It hosts the **A2A 1.0** protocol via the **Microsoft Agent Framework** (`Microsoft.Agents.AI.Hosting.A2A.AspNetCore`) and the upstream **A2A .NET SDK** (`A2A`, `A2A.AspNetCore`), running as an ASP.NET Core application in Kubernetes.

**Core design principle:** Plugin-based provider architecture with normalized data models. Each social media platform is an independent provider assembly.

### Project Structure

- **`src/SocialAgent.Core/`** — Domain models (`SocialPost`, `SocialNotification`, `SocialProfile`, `EngagementSummary`), provider interface (`ISocialMediaProvider`), analytics interface (`IAnalyticsService`)
- **`src/SocialAgent.Data/`** — EF Core `SocialAgentDbContext`, repository pattern (`ISocialDataRepository`), supports PostgreSQL (prod) and SQLite (dev)
- **`src/SocialAgent.Data.Migrations.Sqlite/`**, **`src/SocialAgent.Data.Migrations.Npgsql/`** — EF Core migrations. EF cannot resolve two providers' migrations from a single assembly, so each dialect has its own; `AddSocialAgentData` points the context at the right one via `MigrationsAssembly`
- **`src/SocialAgent.Analytics/`** — Analytics engine computing engagement summaries, top posts, follower insights, platform comparisons
- **`src/SocialAgent.Providers.Mastodon/`** — Mastodon REST API client implementing `ISocialMediaProvider`
- **`src/SocialAgent.Providers.Bluesky/`** — Bluesky AT Protocol client implementing `ISocialMediaProvider`
- **`src/SocialAgent.Providers.Threads/`** — Threads Graph API v1.0 client implementing `ISocialMediaProvider`. Adds `ThreadsTokenStore` (in-memory current token + expiry) and a `RefreshTokenAsync` method on the provider; the host owns the refresh schedule via `ThreadsTokenRefreshService`.
- **`src/SocialAgent.Host/`** — ASP.NET Core host, A2A request handler (`SocialAgentA2AHandler` implementing `A2A.IAgentHandler`), skill dispatcher (`SkillDispatcher`), skill metadata (`SkillCatalog`), stub `AIAgent` (`SocialAgentStubAgent`, framework-required name carrier), background polling service, and `ThreadsTokenRefreshService` (registered only when Threads is enabled — seeds the token from DB on startup, refreshes ahead of `RefreshThresholdDays`, persists via `ISocialDataRepository`)
- **`tests/`** — MSTest unit tests with NSubstitute for mocking. `SocialAgent.TestSupport` provides `StubHttpMessageHandler` (records requests, replays canned responses) and `StubHttpClientFactory` for provider tests. Tests marked `[TestCategory("Integration")]` hit live APIs and call `Assert.Inconclusive` when their credentials are absent
- **`deploy/k8s/`** — Kubernetes manifests (Deployment, Service, ConfigMap, Secret). The pod runs non-root with a read-only root filesystem

### A2A Protocol

The agent speaks **A2A protocol version 1.0**. Endpoints:
- **`GET /.well-known/agent-card.json`** — Agent card (A2A 1.0 discovery path)
- **`POST /a2a`** — JSON-RPC binding (methods: `SendMessage`, `GetTask`, etc., per `A2A.A2AMethods`)
- **`POST /a2a/message:send`**, **`/a2a/tasks/{id}`**, etc. — HTTP+JSON binding routes

Both transports are mapped to the same `/a2a` prefix; clients pick whichever they prefer.

Seven skills are exposed: `engagement-summary`, `top-posts`, `recent-mentions`, `follower-insights`, `platform-comparison`, `check-notifications`, `provider-status`. Skill dispatch is deterministic (keyword match, optionally LLM-assisted via `SkillRouter`) — there is no LLM in the request path by default. The `AIAgent` registered with the framework is a stub used only as a name carrier; all request handling flows through `SocialAgentA2AHandler`.

The `providerId` parameter is resolved by `ProviderSelection` before any query, because the repository filters by exact, case-sensitive id and an unrecognised value would silently return `[]`. It resolves against the **known** providers (`ProviderSelection.KnownProviderIds`: enabled ones plus any with stored posts/notifications, via `ISocialDataRepository.GetStoredProviderIdsAsync`), so a null filter ("every provider") only ever stands in for a list naming all of them. Resolution is case-insensitive; absent, null, `all` or `*` means every provider; a comma-separated string or JSON array means every provider when it names all the known ones, or the one it names; any other subset, unknown id or non-string value is rejected without querying, with the JSON reply `{"error", "validProviderIds"}`. Never treat a malformed `providerId` as absent: that widens the query. Skill parameters are read from both the message and the request envelope metadata (`SocialAgentA2AHandler.MergeParameters`, message wins). `SkillCatalog.TakesProviderId` says which skills take it. Every front end (A2A skills, MCP tools and resources) resolves through `SocialQueries.ResolveProviderAsync`, which wraps `ProviderSelection`; a new front end must too.

"Mentions" everywhere means notification types `mention` **and** `reply` (`NotificationTypes.Mentions`): Bluesky and Threads report a reply as its own type, and filtering on `mention` alone hid every reply.

### MCP Protocol

`/mcp` is an MCP server (`ModelContextProtocol.AspNetCore` 2.2.0, Streamable HTTP, **stateless**, protocol 2026-07-28), behind the same API key as `/a2a` outside Development. Code is in `src/SocialAgent.Host/Mcp/`.
- **Shared path:** A2A skills (`SkillDispatcher`) and MCP (`SocialTools`, `SocialResources`) both call `SocialQueries` (scoped). Keep the A2A output byte-identical when touching it (PascalCase, indented); MCP uses `ToolJson` (camelCase, nulls omitted, compact).
- **Tools** (`SocialTools`): 7 read-only tools. Each returns `CallToolResult` from `ToolJson.Result`: text = summary line + `\n` + compact JSON, and the same object as `structuredContent`, with `OutputSchemaType` set. Output types must be objects (wrap lists), since 2025-11-25 clients require `type: object`. Rejections use `ToolJson.Error` (`isError`, `{error, validProviderIds}`, no structured content). The JSON is in the text too, as the MCP spec recommends, for clients that pass only the text block to the model. Don't remove it: RockBot's bridge (since rockbot#870) recognises the summary-line + JSON shape and shows the data once.
- **MRTR:** an unparseable `since` asks once via `McpQuestion` (key `socialagent`) when `McpQuestion.CanAsk`; otherwise the default window, with a notice. Never required.
- **Resources** (`SocialResources`, read by `SocialResourceReader`): `social://providers`, `social://mentions`, `social://mentions/{providerId}`, `social://notifications/unread`, `social://posts/{providerId}/{postId}`. Every payload starts with `marker` (16 hex chars of SHA-256 over the listed ids, plus counts for a post; for providers, each one's last poll outcome from `ProviderPollOutcomes`, not a live check). The unread resource lists the 50 newest plus a SQL `count`.
- **Push** (`SocialSubscriptions.ListenAsync`, the `subscriptions/listen` handler): the polling loop publishes `SocialChange`s on `ISocialChanges` (in-process singleton) — `Mentions` when new mention/reply rows are inserted, `Unread` on a new unread row or a read-state change, `Post` per own post whose counts moved, `Providers` when a provider's poll flips between success and failure. A stream subscribes before its first reads, acks only URIs that resolve, re-reads affected resources and notifies only when the marker moved, and ends after `StreamMinutes`. Caps per caller (`SubscriptionOptions`); every API-key caller shares one identity, so caps are effectively global. **Single replica only**: there is no backplane.
- **MCP Apps:** `get_recent_mentions` carries `[McpAppUi]` pointing at `ui://socialagent/mentions.html` (embedded `Mcp/mentions.html`, `SocialAppResources`). The view sets mention text with `textContent` only. The Apps API is experimental in 2.2.0 (`MCPEXP003` suppressed in the host project).
- **Events (SEP-3415):** `Mcp/Events/`. The SDK has no Events support, so `SocialEvents.Register` adds raw `McpServerOptions.RequestHandlers` (`events/list|poll|stream|subscribe|unsubscribe`, `RoutingNameParameter = "name"` so the SDK enforces `Mcp-Name`; `MCPEXP002` suppressed in that file) and the `io.modelcontextprotocol/events` capability extension. Event types are `social.mention` / `social.reply` (`SocialEventTypes`). Cursors (`EventCursor`) encode a `NotificationPosition` = (`SocialNotification.StoredAt`, `Id`). `StoredAt` is set by the repository on insert and never moves backwards (it steps past the newest row if the clock did); `IsBackfill` is set by the polling loop on a provider's first poll (no `PollState`), and the event query (`SocialDataRepository.StoredAfterQuery`) leaves backfill out. Never filter events by age: late finds after an outage are news. Push and webhook workers wake on the `ISocialChanges` `Mentions` change; stream `_meta.subscriptionId` is the request id's JSON value (numbers stay numbers). Webhooks (`Events/Webhooks/`): in-memory subscriptions with finite TTL, one sequential worker each, state behind the subscription's lock. Outcomes: delivered; skipped (410/413, or a non-transient 4xx on every attempt); unreachable (anything else, including 408/429) → suspend and **hold** the event until a refresh or `SuspendedProbeMinutes` probe; expired (never POST past the grant; retry waits are bounded by it). A pending event keeps its `webhook-id` across suspension (`WebhookSubscription.WebhookIdFor`). Refresh and expiry are atomic under `_sync` (`RefreshLocked`; an expired entry is replaced, not extended). Challenges are pinned to the addresses they were rate limited against (`WebhookSender.PinnedAddressesKey`) on the unpooled `socialagent-webhook-verification` client. `StoredAt`/`IsBackfill` are `[JsonIgnore]`: A2A and MCP tools serialize `SocialNotification` directly. Retention never purges inside the replay window (`PurgeOldNotificationsAsync` `storedBefore`). Event `providerId`: absent/null/`all`/`*` = every provider; blank is rejected. No shared lock is held across an await (the challenge runs unlocked). Standard Webhooks signing, a challenge per (caller, URL) limited per host and per resolved IP, `TrustedCallbackPrefixes` matched on scheme/host/port and whole path segments, `CallbackAddressGuard` (incl. NAT64) as the `ConnectCallback` of the `socialagent-webhooks` HttpClient, which has `UseProxy = false`, no loggers, and is excluded from tracing (callback URLs may carry tokens). Error `data` goes in `McpProtocolException.Data`. `providerId` for events is validated against the configured providers (a subscription is about future events), not `ProviderSelection`, but is just as strict: unknown or malformed ids are rejected, never widened. The client-facing contract is `docs/mcp-events.md`; keep it in step with behaviour changes.
- **Client hang-ups:** disconnecting is how a client ends a stream, so it is not an error. The SDK lets the resulting `OperationCanceledException` escape the pipeline and logs a cancelled handler at Warning; `ClientDisconnects` (Telemetry) swallows the first in middleware just inside `UseSerilogRequestLogging`, and filters the second out of Serilog (SDK categories only, not timeouts). A handler returning normally on cancellation does not avoid the warning: the SDK then writes the response with the cancelled token.
- **Tests:** `tests/SocialAgent.Host.Tests/Mcp/` run the real host through `WebApplicationFactory<Program>` (`SocialAgentApp`: temp SQLite, fake providers, background loops removed; `PollAsync` runs one `PollOnceAsync`; `Logs` captures Serilog output after its filters, via `ReadFrom.Services`), and the SDK client. `McpSubscriptionTests.Listener` is the listen test client. `Mcp/Events/` has `EventsClient` (raw `events/*` requests with `Mcp-Name`) and `WebhookReceiver` (a real loopback Kestrel endpoint that answers the challenge; tests set `AllowInsecureHttp`/`AllowPrivateNetworks` and short retry delays, and poll once in `TestInitialize` so later polls aren't backfill). `NotificationEventStoreTests` runs the event queries and the migration upgrade on SQLite, and on PostgreSQL when `SOCIALAGENT_TEST_POSTGRES` is set.

### Provider Plugin Pattern

Each provider implements `ISocialMediaProvider` and is registered via DI extension methods. Providers are conditionally enabled via configuration. The polling service iterates all registered providers on a configurable interval.

**Provider HTTP conventions** — these exist because violating them caused production bugs:

- A provider is a **singleton** (so cached state such as the Bluesky session or the Mastodon account id is shared), but it takes `IHttpClientFactory` and resolves a client **per call**. Never inject `HttpClient` into a singleton: `AddHttpClient<T>` registers `T` as transient, and capturing it in a singleton pins the message handler for the process lifetime, which defeats handler rotation and leaves DNS stale.
- Set `Authorization` on the `HttpRequestMessage`, never on `HttpClient.DefaultRequestHeaders`. The handler is pooled and shared between the polling loop and A2A request threads; `HttpHeaders` is not thread-safe.
- Never put a credential in a URL. Request URIs reach OpenTelemetry spans and exception messages.
- Providers page until they pass the `since` cutoff, bounded by a `MaxPages` constant. A single fixed page silently drops data when a poll interval is busy.
- Provider HTTP clients get `AddStandardResilienceHandler()` and a 30s timeout.
- Provider options are validated with `ValidateOnStart` so misconfiguration fails at startup.
- **Bluesky reports an expired access token as HTTP 400**, with XRPC error `ExpiredToken` or `InvalidToken` — not 401. Access tokens live 120 minutes; the provider refreshes proactively from the JWT `exp` claim and reactively on those errors. Do not trust a stubbed test of an external API's error shape: check the real service, as the first version of this recovery was "tested" against an invented 401 and failed in production.

### Key Conventions

- **Nullable reference types** enabled — respect null-safety throughout
- **ImplicitUsings** enabled — no common using statements needed
- **TreatWarningsAsErrors** enabled — all warnings are build errors
- **Central Package Management** — all package versions in `Directory.Packages.props`
- **Async-first** — all I/O is Task-based
- **NSubstitute** is the mocking framework for tests
- **Configuration** — standard .NET config stack: `appsettings.json`, environment variables, user secrets, k8s Secrets
- **Database** — EF Core with SQLite for dev, PostgreSQL for prod. Schema changes go through **EF Core migrations**: add the migration to *both* `SocialAgent.Data.Migrations.Sqlite` and `SocialAgent.Data.Migrations.Npgsql`, or the other dialect silently falls behind. `DatabaseMigrationService` applies pending migrations at startup, and adopts a pre-1.5.0 database (schema present, no `__EFMigrationsHistory`) by recording as applied each migration listed in `DatabaseMigrationService.LegacyMigrations` whose table already exists; `MigrateAsync` then creates what is missing. Pre-1.5.0 databases are not uniform (1.3.x lacks `ProviderTokens`), so never collapse those migrations into one baseline. Migrations added from 1.5.0 on need no entry there. **On SQLite, `DateTimeOffset` is stored as UTC ticks** (`UtcTicksDateTimeOffsetConverter`, applied to every `DateTimeOffset` property by a SQLite-only convention in `SocialAgentDbContext.ConfigureConventions`), because SQLite cannot compare or order EF's TEXT form; values read back at offset zero, as from PostgreSQL. New `DateTimeOffset` columns need nothing extra. Do not use EF's `DateTimeOffsetToBinaryConverter`: it orders by local clock time, not by instant. A model change that applies to one provider only (like this convention) gets a migration in that dialect only; that is the one exception to keeping both in step. SQLite column type changes are table rebuilds, which EF cannot order raw SQL against, so put any data conversion in a separate, later migration (see `ConvertDateTimeOffsetTextToUtcTicks`). Note: `IHistoryRepository.ExistsAsync()` reports **true on Npgsql even when the history table is absent**, so that detection queries the catalogue directly — verified against a real PostgreSQL 17 server, not just SQLite.
- **Polling** — posts are re-fetched across a trailing `SocialAgent:EngagementRefreshDays` window (default 7) on every poll so their engagement counts stay current; fetching only since the last poll froze each post's counts at its first sighting. Notifications fetch only since the last poll. Providers must therefore tolerate a multi-day `since` cheaply — mind per-post API calls such as Threads insights.
- **Analytics** — aggregate in SQL via the `ISocialDataRepository` aggregate methods. Do not pull a retention window into memory to sum it.
- **Health checks** — `/health/ready` is tagged `ready` and exercises the database; `/health/live` deliberately runs no checks, so a database blip does not restart the pod.

### Future Integration

This agent is designed to collaborate with [RockBot](https://github.com/MarimerLLC/rockbot) via the A2A protocol. RockBot can discover this agent's capabilities via the agent card endpoint and invoke skills via `/a2a`.
