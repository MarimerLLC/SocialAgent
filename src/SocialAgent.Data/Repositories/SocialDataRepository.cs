using Microsoft.EntityFrameworkCore;
using SocialAgent.Core.Models;

namespace SocialAgent.Data.Repositories;

public class SocialDataRepository(SocialAgentDbContext db) : ISocialDataRepository
{
    public async Task<PostUpsertResult> UpsertPostsAsync(IEnumerable<SocialPost> posts, CancellationToken ct = default)
    {
        var incoming = posts.ToList();
        if (incoming.Count == 0)
        {
            return new PostUpsertResult(0, []);
        }

        // One lookup for the whole batch instead of a SELECT per post.
        var providerIds = incoming.Select(p => p.ProviderId).Distinct().ToList();
        var platformIds = incoming.Select(p => p.PlatformPostId).Distinct().ToList();
        var existing = await db.Posts
            .Where(p => providerIds.Contains(p.ProviderId) && platformIds.Contains(p.PlatformPostId))
            .ToDictionaryAsync(p => (p.ProviderId, p.PlatformPostId), ct);

        var now = DateTimeOffset.UtcNow;
        var inserted = 0;
        var changed = new List<SocialPost>();
        foreach (var post in incoming)
        {
            if (existing.TryGetValue((post.ProviderId, post.PlatformPostId), out var match))
            {
                if (db.Entry(match).State != EntityState.Added && !changed.Contains(match)
                    && (match.LikeCount != post.LikeCount || match.RepostCount != post.RepostCount
                        || match.ReplyCount != post.ReplyCount))
                {
                    changed.Add(match);
                }
                match.LikeCount = post.LikeCount;
                match.RepostCount = post.RepostCount;
                match.ReplyCount = post.ReplyCount;
                match.LastUpdated = now;
            }
            else
            {
                db.Posts.Add(post);
                // A batch can repeat a post; only the first copy is new.
                existing[(post.ProviderId, post.PlatformPostId)] = post;
                inserted++;
            }
        }
        await db.SaveChangesAsync(ct);
        return new PostUpsertResult(inserted, changed);
    }

    public async Task<SocialPost?> GetPostAsync(string providerId, string platformPostId, CancellationToken ct = default)
    {
        return await db.Posts.FirstOrDefaultAsync(
            p => p.ProviderId == providerId && p.PlatformPostId == platformPostId, ct);
    }

    public async Task<IReadOnlyList<SocialPost>> GetPostsAsync(
        string? providerId = null, DateTimeOffset? since = null,
        bool? isOwnPost = null, int? limit = null, CancellationToken ct = default)
    {
        var query = db.Posts.AsQueryable();
        if (providerId is not null) query = query.Where(p => p.ProviderId == providerId);
        if (since is not null) query = query.Where(p => p.CreatedAt >= since);
        if (isOwnPost is not null) query = query.Where(p => p.IsOwnPost == isOwnPost);
        query = query.OrderByDescending(p => p.CreatedAt);
        if (limit is not null) query = query.Take(limit.Value);
        return await query.ToListAsync(ct);
    }

    public async Task<IReadOnlyList<SocialPost>> GetTopPostsByEngagementAsync(
        int count, string? providerId = null, DateTimeOffset? since = null, CancellationToken ct = default)
    {
        var query = db.Posts.Where(p => p.IsOwnPost);
        if (providerId is not null) query = query.Where(p => p.ProviderId == providerId);
        if (since is not null) query = query.Where(p => p.CreatedAt >= since);
        return await query
            .OrderByDescending(p => p.LikeCount + p.RepostCount + p.ReplyCount)
            .Take(count)
            .ToListAsync(ct);
    }

    public async Task<NotificationUpsertResult> UpsertNotificationsAsync(IEnumerable<SocialNotification> notifications, CancellationToken ct = default)
    {
        var incoming = notifications.ToList();
        if (incoming.Count == 0)
        {
            return new NotificationUpsertResult([], 0);
        }

        // One lookup for the whole batch instead of a SELECT per notification.
        var providerIds = incoming.Select(n => n.ProviderId).Distinct().ToList();
        var platformIds = incoming.Select(n => n.PlatformNotificationId).Distinct().ToList();
        var existing = await db.Notifications
            .Where(n => providerIds.Contains(n.ProviderId) && platformIds.Contains(n.PlatformNotificationId))
            .ToDictionaryAsync(n => (n.ProviderId, n.PlatformNotificationId), ct);

        var inserted = new List<SocialNotification>();
        var readStateChanged = 0;
        // One time for the whole batch; ties are broken by Id when events are read in order.
        // Assigned lazily, only when something is new.
        DateTimeOffset? storedAt = null;
        foreach (var notification in incoming)
        {
            if (existing.TryGetValue((notification.ProviderId, notification.PlatformNotificationId), out var match))
            {
                if (match.IsRead != notification.IsRead && db.Entry(match).State != EntityState.Added)
                {
                    readStateChanged++;
                }
                match.IsRead = notification.IsRead;
                // Rows stored before notifications carried a link pick it up on the next sighting.
                match.Url ??= notification.Url;
            }
            else
            {
                notification.StoredAt = storedAt ??= await NextStoredAtAsync(ct);
                db.Notifications.Add(notification);
                existing[(notification.ProviderId, notification.PlatformNotificationId)] = notification;
                inserted.Add(notification);
            }
        }
        await db.SaveChangesAsync(ct);
        return new NotificationUpsertResult(inserted, readStateChanged);
    }

    /// <summary>
    /// Now, or just after the newest stored row if the clock has stepped back since: event cursors
    /// rely on <see cref="SocialNotification.StoredAt"/> only moving forward. The polling loop is
    /// the only writer, so reading the newest value first is enough.
    /// </summary>
    private async Task<DateTimeOffset> NextStoredAtAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var latest = await GetLatestNotificationPositionAsync(ct);
        // One microsecond, the finest step PostgreSQL keeps.
        return latest is { } l && l.StoredAt >= now ? l.StoredAt.AddTicks(10) : now;
    }

    /// <summary>
    /// The event query: non-backfill notifications of <paramref name="types"/> stored after
    /// <paramref name="after"/>, in stored order. Public so its SQL can be checked per provider.
    /// </summary>
    public static IQueryable<SocialNotification> StoredAfterQuery(IQueryable<SocialNotification> source,
        NotificationPosition after, IReadOnlyCollection<string> types, string? providerId)
    {
        var storedAt = after.StoredAt;
        var id = after.Id;
        var typeList = types.ToList();
        var query = source
            .Where(n => n.StoredAt > storedAt || (n.StoredAt == storedAt && string.Compare(n.Id, id) > 0))
            .Where(n => !n.IsBackfill && typeList.Contains(n.Type));
        if (providerId is not null) query = query.Where(n => n.ProviderId == providerId);
        return query.OrderBy(n => n.StoredAt).ThenBy(n => n.Id);
    }

    public async Task<bool> AnyNotificationsStoredBeforeAsync(NotificationPosition after, DateTimeOffset before,
        IReadOnlyCollection<string> types, string? providerId, CancellationToken ct = default) =>
        await StoredAfterQuery(db.Notifications, after, types, providerId).AnyAsync(n => n.StoredAt < before, ct);

    public async Task<NotificationPosition?> GetLatestNotificationPositionAsync(CancellationToken ct = default)
    {
        var latest = await db.Notifications
            .OrderByDescending(n => n.StoredAt).ThenByDescending(n => n.Id)
            .Select(n => new { n.StoredAt, n.Id })
            .FirstOrDefaultAsync(ct);
        return latest is null ? null : new NotificationPosition(latest.StoredAt, latest.Id);
    }

    public async Task<IReadOnlyList<SocialNotification>> GetNotificationsStoredAfterAsync(
        NotificationPosition after, IReadOnlyCollection<string> types, string? providerId, int limit,
        CancellationToken ct = default)
    {
        return await StoredAfterQuery(db.Notifications.AsNoTracking(), after, types, providerId).Take(limit).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<SocialNotification>> GetNotificationsAsync(
        string? providerId = null, string? type = null,
        DateTimeOffset? since = null, int? limit = null,
        IReadOnlyCollection<string>? types = null, CancellationToken ct = default)
    {
        var query = db.Notifications.AsQueryable();
        if (providerId is not null) query = query.Where(n => n.ProviderId == providerId);
        if (type is not null) query = query.Where(n => n.Type == type);
        if (types is not null)
        {
            var typeList = types.ToList();
            query = query.Where(n => typeList.Contains(n.Type));
        }
        if (since is not null) query = query.Where(n => n.CreatedAt >= since);
        query = query.OrderByDescending(n => n.CreatedAt);
        if (limit is not null) query = query.Take(limit.Value);
        return await query.ToListAsync(ct);
    }

    public async Task<IReadOnlyList<SocialNotification>> GetUnreadNotificationsAsync(
        string? providerId = null, CancellationToken ct = default)
    {
        var query = db.Notifications.Where(n => !n.IsRead);
        if (providerId is not null) query = query.Where(n => n.ProviderId == providerId);
        return await query.OrderByDescending(n => n.CreatedAt).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<SocialNotification>> GetUnreadNotificationsAsync(
        string? providerId, int limit, CancellationToken ct = default)
    {
        var query = db.Notifications.Where(n => !n.IsRead);
        if (providerId is not null) query = query.Where(n => n.ProviderId == providerId);
        return await query.OrderByDescending(n => n.CreatedAt).Take(limit).ToListAsync(ct);
    }

    public async Task<int> CountUnreadNotificationsAsync(string? providerId = null, CancellationToken ct = default)
    {
        var query = db.Notifications.Where(n => !n.IsRead);
        if (providerId is not null) query = query.Where(n => n.ProviderId == providerId);
        return await query.CountAsync(ct);
    }

    public async Task<PostEngagementTotals> GetPostEngagementTotalsAsync(
        string? providerId = null, DateTimeOffset? since = null, CancellationToken ct = default)
    {
        var query = db.Posts.Where(p => p.IsOwnPost);
        if (providerId is not null) query = query.Where(p => p.ProviderId == providerId);
        if (since is not null) query = query.Where(p => p.CreatedAt >= since);

        // Aggregated in SQL; the whole period never lands in memory.
        var totals = await query
            .GroupBy(_ => 1)
            .Select(g => new PostEngagementTotals(
                g.Count(),
                g.Sum(p => p.LikeCount),
                g.Sum(p => p.RepostCount),
                g.Sum(p => p.ReplyCount)))
            .FirstOrDefaultAsync(ct);

        return totals;
    }

    public async Task<IReadOnlyDictionary<string, int>> GetNotificationCountsByTypeAsync(
        string? providerId = null, DateTimeOffset? since = null, CancellationToken ct = default)
    {
        var query = db.Notifications.AsQueryable();
        if (providerId is not null) query = query.Where(n => n.ProviderId == providerId);
        if (since is not null) query = query.Where(n => n.CreatedAt >= since);

        return await query
            .GroupBy(n => n.Type)
            .Select(g => new { Type = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Type, x => x.Count, ct);
    }

    public async Task<IReadOnlyList<EngagerTally>> GetEngagerTalliesAsync(
        string? providerId = null, DateTimeOffset? since = null, CancellationToken ct = default)
    {
        var query = db.Notifications.AsQueryable();
        if (providerId is not null) query = query.Where(n => n.ProviderId == providerId);
        if (since is not null) query = query.Where(n => n.CreatedAt >= since);

        return await query
            .GroupBy(n => new { n.FromHandle, n.Type })
            .Select(g => new EngagerTally(g.Key.FromHandle, g.Key.Type, g.Count()))
            .ToListAsync(ct);
    }

    public async Task UpsertProfileAsync(SocialProfile profile, CancellationToken ct = default)
    {
        var existing = await db.Profiles.FindAsync([profile.ProviderId], ct);
        if (existing is null)
        {
            db.Profiles.Add(profile);
        }
        else
        {
            existing.Handle = profile.Handle;
            existing.DisplayName = profile.DisplayName;
            existing.Bio = profile.Bio;
            existing.AvatarUrl = profile.AvatarUrl;
            existing.FollowerCount = profile.FollowerCount;
            existing.FollowingCount = profile.FollowingCount;
            existing.PostCount = profile.PostCount;
            existing.LastUpdated = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<SocialProfile>> GetProfilesAsync(CancellationToken ct = default)
    {
        return await db.Profiles.ToListAsync(ct);
    }

    public async Task<IReadOnlyList<string>> GetStoredProviderIdsAsync(CancellationToken ct = default)
    {
        // Profiles are deliberately not consulted: they are never purged, so a provider whose posts
        // and notifications have all aged out would linger as "stored" forever.
        return await db.Posts.Select(p => p.ProviderId)
            .Union(db.Notifications.Select(n => n.ProviderId))
            .ToListAsync(ct);
    }

    public async Task<PollState?> GetPollStateAsync(string providerId, CancellationToken ct = default)
    {
        return await db.PollStates.FindAsync([providerId], ct);
    }

    public async Task UpsertPollStateAsync(PollState state, CancellationToken ct = default)
    {
        var existing = await db.PollStates.FindAsync([state.ProviderId], ct);
        if (existing is null)
        {
            db.PollStates.Add(state);
        }
        else
        {
            existing.LastPostId = state.LastPostId;
            existing.LastNotificationId = state.LastNotificationId;
            existing.LastPollTime = state.LastPollTime;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<ProviderToken?> GetProviderTokenAsync(string providerId, CancellationToken ct = default)
    {
        return await db.ProviderTokens.FindAsync([providerId], ct);
    }

    public async Task UpsertProviderTokenAsync(ProviderToken token, CancellationToken ct = default)
    {
        var existing = await db.ProviderTokens.FindAsync([token.ProviderId], ct);
        if (existing is null)
        {
            db.ProviderTokens.Add(token);
        }
        else
        {
            existing.AccessToken = token.AccessToken;
            existing.ExpiresAt = token.ExpiresAt;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<int> PurgeOldPostsAsync(DateTimeOffset olderThan, CancellationToken ct = default)
    {
        return await db.Posts
            .Where(p => p.CreatedAt < olderThan)
            .ExecuteDeleteAsync(ct);
    }

    public async Task<int> PurgeOldNotificationsAsync(DateTimeOffset olderThan, CancellationToken ct = default, DateTimeOffset? storedBefore = null)
    {
        // Old by the platform's clock and also stored long ago: a months-old post found today is
        // still a recent event, and event cursors may need to replay it.
        var stored = storedBefore ?? olderThan;
        return await db.Notifications
            .Where(n => n.CreatedAt < olderThan && n.StoredAt < stored)
            .ExecuteDeleteAsync(ct);
    }
}
