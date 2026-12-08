using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;
using SocialAgent.Core.Models;
using SocialAgent.Core.Providers;
using SocialAgent.Data.Repositories;

namespace SocialAgent.Host.Mcp.Events;

/// <summary>An event read from the store, with the position just after it.</summary>
internal sealed record SocialEvent(SocialEventType Type, SocialNotification Notification, NotificationPosition Position)
{
    /// <summary>
    /// The EventOccurrence. <paramref name="cursor"/> is included for push and webhook delivery,
    /// where it is the point to resume from once this event is handled.
    /// </summary>
    public JsonObject ToOccurrence(string? cursor)
    {
        var occurrence = new JsonObject
        {
            // The platform notification is the upstream event, so redelivery keeps its id.
            ["eventId"] = Notification.Id,
            ["name"] = Type.Name,
            ["timestamp"] = Notification.CreatedAt.ToUniversalTime().ToString("O"),
            ["data"] = SocialEventTypes.Payload(Notification),
        };
        if (cursor is not null)
        {
            occurrence["cursor"] = cursor;
        }
        return occurrence;
    }
}

/// <summary>A page of events and the position reading stopped at.</summary>
/// <param name="End">After the last event read.</param>
/// <param name="HasMore">The page was full, so more may follow.</param>
internal sealed record SocialEventPage(IReadOnlyList<SocialEvent> Events, NotificationPosition End, bool HasMore);

/// <summary>Reads events from the stored notifications, in stored order, for every delivery mode.</summary>
internal sealed class SocialEventSource(
    IServiceScopeFactory scopes,
    IEnumerable<ISocialMediaProvider> providers,
    IOptions<EventsOptions> options,
    TimeProvider time)
{
    private readonly EventsOptions _options = options.Value;

    public IReadOnlyCollection<string> ProviderIds { get; } = [.. providers.Select(p => p.ProviderId).Distinct()];

    /// <summary>The position "now": after everything stored so far.</summary>
    public async Task<NotificationPosition> HeadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ISocialDataRepository>();
        return await repository.GetLatestNotificationPositionAsync(ct) ?? EventCursor.Origin;
    }

    /// <summary>
    /// Where a client's cursor resumes. A null cursor starts now. A cursor older than the replay
    /// limit, or than <paramref name="maxAgeMs"/>, starts at that floor, and reports truncation
    /// only if an event of this subscription was actually skipped.
    /// </summary>
    public async Task<(NotificationPosition Position, bool Truncated)> ResolveStartAsync(
        SocialEventType type, SocialEventArguments arguments, string? cursor, long? maxAgeMs, CancellationToken ct)
    {
        if (cursor is null)
        {
            return (await HeadAsync(ct), false);
        }
        if (!EventCursor.TryDecode(cursor, out var position))
        {
            throw EventErrors.InvalidParams("cursor is not one this server issued. Pass null to start from now.");
        }
        if (maxAgeMs is < 0)
        {
            throw EventErrors.InvalidParams("maxAgeMs must not be negative.");
        }

        var now = time.GetUtcNow();
        var floor = now.AddDays(-_options.MaxReplayDays);
        if (maxAgeMs is { } age)
        {
            var ageFloor = now.AddMilliseconds(-Math.Min(age, (now - DateTimeOffset.UnixEpoch).TotalMilliseconds));
            if (ageFloor > floor)
            {
                floor = ageFloor;
            }
        }
        if (position.StoredAt >= floor)
        {
            return (position, false);
        }

        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ISocialDataRepository>();
        var skipped = await repository.AnyNotificationsStoredBeforeAsync(position, floor, [type.NotificationType], arguments.ProviderId, ct);
        return (new NotificationPosition(floor, string.Empty), skipped);
    }

    /// <summary>Up to <paramref name="max"/> stored rows after <paramref name="after"/>, as events.</summary>
    public async Task<SocialEventPage> ReadAsync(SocialEventType type, SocialEventArguments arguments,
        NotificationPosition after, int max, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<ISocialDataRepository>();
        var rows = await repository.GetNotificationsStoredAfterAsync(after, [type.NotificationType], arguments.ProviderId, max, ct);
        var events = rows.Select(row => new SocialEvent(type, row, new NotificationPosition(row.StoredAt, row.Id))).ToList();
        var end = rows.Count == 0 ? after : new NotificationPosition(rows[^1].StoredAt, rows[^1].Id);
        return new SocialEventPage(events, end, rows.Count == max);
    }
}
