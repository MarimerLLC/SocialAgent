using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SocialAgent.Core.Models;
using SocialAgent.Data;
using SocialAgent.Data.Repositories;

namespace SocialAgent.Host.Tests;

/// <summary>
/// The repository side of MCP events, on a real database: stored order, what is left out, a
/// StoredAt that never goes back, and the migration that adds the columns to existing rows.
/// </summary>
public abstract class NotificationEventStoreTests
{
    private static readonly string[] Mentions = [NotificationTypes.Mention];

    protected abstract SocialAgentDbContext CreateContext();

    /// <summary>The value a raw INSERT uses for a DateTimeOffset column in this dialect.</summary>
    protected abstract object Raw(DateTimeOffset value);

    protected abstract Task ResetAsync();

    /// <summary>Ends the test as inconclusive when the database isn't available.</summary>
    protected virtual void RequireDatabase() { }

    [TestInitialize]
    public async Task PrepareAsync()
    {
        RequireDatabase();
        await ResetAsync();
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
    }

    private static SocialNotification Notification(string id, string type = NotificationTypes.Mention, string provider = "bluesky",
        bool backfill = false) => new()
    {
        Id = $"{provider}:{id}", ProviderId = provider, PlatformNotificationId = id, Type = type, FromHandle = "alice",
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5), IsBackfill = backfill,
    };

    private async Task StoreAsync(params SocialNotification[] notifications)
    {
        await using var db = CreateContext();
        await new SocialDataRepository(db).UpsertNotificationsAsync(notifications);
    }

    private async Task<IReadOnlyList<SocialNotification>> AfterAsync(NotificationPosition after, string? provider = null)
    {
        await using var db = CreateContext();
        return await new SocialDataRepository(db).GetNotificationsStoredAfterAsync(after, Mentions, provider, 100);
    }

    private static NotificationPosition Origin => new(new DateTimeOffset(0, TimeSpan.Zero), "");

    [TestMethod]
    public async Task Events_are_read_in_stored_order_after_a_position()
    {
        await StoreAsync(Notification("b"), Notification("a"));
        await Task.Delay(20);
        await StoreAsync(Notification("0-later"));

        var all = await AfterAsync(Origin);
        CollectionAssert.AreEqual(new[] { "bluesky:a", "bluesky:b", "bluesky:0-later" }, all.Select(n => n.Id).ToArray(),
            "by StoredAt, then Id within a batch");

        var afterSecond = await AfterAsync(new NotificationPosition(all[1].StoredAt, all[1].Id));
        CollectionAssert.AreEqual(new[] { "bluesky:0-later" }, afterSecond.Select(n => n.Id).ToArray());

        var afterFirst = await AfterAsync(new NotificationPosition(all[0].StoredAt, all[0].Id));
        CollectionAssert.AreEqual(new[] { "bluesky:b", "bluesky:0-later" }, afterFirst.Select(n => n.Id).ToArray(), "a tie on StoredAt");

        await using var db = CreateContext();
        var latest = await new SocialDataRepository(db).GetLatestNotificationPositionAsync();
        Assert.AreEqual(new NotificationPosition(all[2].StoredAt, all[2].Id), latest);
    }

    [TestMethod]
    public async Task Backfill_other_types_and_other_providers_are_left_out()
    {
        await StoreAsync(
            Notification("old", backfill: true),
            Notification("like", type: "like"),
            Notification("m", provider: "mastodon"),
            Notification("keep"));

        CollectionAssert.AreEqual(new[] { "bluesky:keep" }, (await AfterAsync(Origin, "bluesky")).Select(n => n.Id).ToArray());
        Assert.HasCount(2, await AfterAsync(Origin));
    }

    [TestMethod]
    public async Task StoredAt_never_goes_back_even_if_the_clock_does()
    {
        var future = DateTimeOffset.UtcNow.AddHours(1);
        await using (var db = CreateContext())
        {
            var ahead = Notification("ahead");
            ahead.StoredAt = future;
            db.Notifications.Add(ahead);
            await db.SaveChangesAsync();
        }

        await StoreAsync(Notification("next"));

        var stored = await AfterAsync(Origin);
        Assert.AreEqual("bluesky:next", stored[^1].Id);
        Assert.IsGreaterThan(future, stored[^1].StoredAt);
    }

    [TestMethod]
    public async Task Any_stored_before_says_whether_a_floor_skips_an_event()
    {
        await StoreAsync(Notification("m1"));
        await using var db = CreateContext();
        var repository = new SocialDataRepository(db);

        Assert.IsTrue(await repository.AnyNotificationsStoredBeforeAsync(Origin, DateTimeOffset.UtcNow.AddMinutes(1), Mentions, null));
        Assert.IsFalse(await repository.AnyNotificationsStoredBeforeAsync(Origin, DateTimeOffset.UtcNow.AddHours(-1), Mentions, null));
        Assert.IsFalse(await repository.AnyNotificationsStoredBeforeAsync(Origin, DateTimeOffset.UtcNow.AddMinutes(1), Mentions, "mastodon"));
    }

    [TestMethod]
    public async Task Retention_keeps_an_old_post_stored_recently()
    {
        var old = Notification("old-post");
        old.CreatedAt = DateTimeOffset.UtcNow.AddDays(-60);
        await StoreAsync(old);
        await using var db = CreateContext();
        var repository = new SocialDataRepository(db);

        Assert.AreEqual(0, await repository.PurgeOldNotificationsAsync(DateTimeOffset.UtcNow.AddDays(-30),
            storedBefore: DateTimeOffset.UtcNow.AddDays(-30)));
        Assert.AreEqual(1, await repository.PurgeOldNotificationsAsync(DateTimeOffset.UtcNow.AddDays(-30),
            storedBefore: DateTimeOffset.UtcNow.AddMinutes(1)));
    }

    [TestMethod]
    public async Task A_timestamp_in_another_offset_is_stored_as_the_same_instant()
    {
        // Npgsql refuses a non-zero offset for timestamptz and fails the whole batch; a provider
        // passing one through (a Bluesky reply stamped +01:00) stopped all its notifications.
        var authored = new DateTimeOffset(2026, 12, 15, 10, 0, 0, TimeSpan.FromHours(1));
        var reply = Notification("offset");
        reply.CreatedAt = authored;
        await StoreAsync(reply, Notification("utc"));

        await using (var db = CreateContext())
        {
            await new SocialDataRepository(db).UpsertPostsAsync([new SocialPost
            {
                Id = "bluesky:post", ProviderId = "bluesky", PlatformPostId = "post", AuthorHandle = "alice",
                Content = "hi", CreatedAt = authored, IsOwnPost = false,
            }]);
        }

        await using var read = CreateContext();
        var stored = await read.Notifications.AsNoTracking().SingleAsync(n => n.Id == "bluesky:offset");
        Assert.AreEqual(authored, stored.CreatedAt, "the same instant");
        Assert.AreEqual(TimeSpan.Zero, stored.CreatedAt.Offset);
        Assert.AreEqual(authored, (await read.Posts.AsNoTracking().SingleAsync()).CreatedAt);
    }

    [TestMethod]
    public async Task Upgrading_keeps_existing_rows_as_backfill_stored_at_their_creation_time()
    {
        await ResetAsync();
        await using var db = CreateContext();
        var migrations = db.Database.GetMigrations().ToList();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(migrations[^2]);
        var created = new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"Notifications\" (\"Id\", \"ProviderId\", \"PlatformNotificationId\", \"Type\", \"FromHandle\", \"CreatedAt\", \"IsRead\") " +
            "VALUES ({0}, {1}, {2}, {3}, {4}, {5}, {6})",
            "bluesky:old", "bluesky", "old", "mention", "alice", Raw(created), false);

        await migrator.MigrateAsync();

        var row = await db.Notifications.AsNoTracking().SingleAsync();
        Assert.IsTrue(row.IsBackfill);
        Assert.AreEqual(created, row.StoredAt);
        Assert.IsEmpty(await AfterAsync(Origin), "history is never an event");
    }
}

[TestClass]
public sealed class SqliteNotificationEventStoreTests : NotificationEventStoreTests
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"socialagent-events-{Guid.NewGuid():N}.db");

    protected override SocialAgentDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<SocialAgentDbContext>()
            .UseSqlite($"Data Source={_path}", sqlite => sqlite.MigrationsAssembly(ServiceCollectionExtensions.SqliteMigrationsAssembly))
            .Options);

    protected override object Raw(DateTimeOffset value) => value.UtcTicks;

    protected override Task ResetAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
        return Task.CompletedTask;
    }

    [TestCleanup]
    public Task CleanupAsync() => ResetAsync();
}

/// <summary>
/// The same on PostgreSQL. Opt in with <c>SOCIALAGENT_TEST_POSTGRES</c> (a scratch database,
/// dropped and recreated by each test), as for <see cref="DatabaseMigrationServicePostgresTests"/>.
/// </summary>
[TestClass]
[TestCategory("Integration")]
public sealed class PostgresNotificationEventStoreTests : NotificationEventStoreTests
{
    private readonly string? _connectionString = Environment.GetEnvironmentVariable("SOCIALAGENT_TEST_POSTGRES");

    protected override void RequireDatabase()
    {
        if (string.IsNullOrWhiteSpace(_connectionString))
        {
            Assert.Inconclusive("Set SOCIALAGENT_TEST_POSTGRES to run the PostgreSQL event store tests.");
        }
    }

    protected override SocialAgentDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<SocialAgentDbContext>()
            .UseNpgsql(_connectionString, npgsql => npgsql.MigrationsAssembly(ServiceCollectionExtensions.NpgsqlMigrationsAssembly))
            .Options);

    protected override object Raw(DateTimeOffset value) => value;

    protected override async Task ResetAsync()
    {
        await using var db = CreateContext();
        await db.Database.EnsureDeletedAsync();
    }
}

/// <summary>The event query translates for PostgreSQL; runs everywhere, no server needed.</summary>
[TestClass]
public sealed class NpgsqlEventQueryTranslationTests
{
    [TestMethod]
    public void The_event_query_translates_to_sql()
    {
        using var db = new SocialAgentDbContext(new DbContextOptionsBuilder<SocialAgentDbContext>()
            .UseNpgsql("Host=unused").Options);

        var sql = SocialDataRepository.StoredAfterQuery(db.Notifications,
            new NotificationPosition(DateTimeOffset.UtcNow, "bluesky:x"), [NotificationTypes.Reply], "bluesky").ToQueryString();

        StringAssert.Contains(sql, "\"StoredAt\"");
        StringAssert.Contains(sql, "ORDER BY n.\"StoredAt\", n.\"Id\"");
        StringAssert.Contains(sql, "NOT (n.\"IsBackfill\")");
    }
}
