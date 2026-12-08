using SocialAgent.Data.Repositories;

namespace SocialAgent.Host.Services;

public class DataRetentionService(
    IServiceScopeFactory scopeFactory,
    ILogger<DataRetentionService> logger,
    IConfiguration configuration) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retentionDays = configuration.GetValue("SocialAgent:RetentionDays", 30);
        var intervalHours = configuration.GetValue("SocialAgent:RetentionCheckIntervalHours", 24);

        logger.LogInformation(
            "Data retention service starting: {RetentionDays} day retention, checking every {Interval}h",
            retentionDays, intervalHours);

        // Delay startup to let migrations complete
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PurgeOldDataAsync(retentionDays, stoppingToken);
            }
            // Only a fired stoppingToken means shutdown; see SocialMediaPollingService.
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Error during data retention purge");
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(intervalHours), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PurgeOldDataAsync(int retentionDays, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-retentionDays);

        using var scope = scopeFactory.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<ISocialDataRepository>();

        var postsDeleted = await repository.PurgeOldPostsAsync(cutoff, ct);
        // Never purge inside the MCP event replay window, even with a shorter retention.
        var replayDays = configuration.GetValue("SocialAgent:Mcp:Events:MaxReplayDays", 7.0);
        var storedCutoff = DateTimeOffset.UtcNow.AddDays(-Math.Max(retentionDays, replayDays));
        var notificationsDeleted = await repository.PurgeOldNotificationsAsync(cutoff, ct, storedCutoff);

        if (postsDeleted > 0 || notificationsDeleted > 0)
        {
            logger.LogInformation(
                "Data retention purge: deleted {Posts} posts and {Notifications} notifications older than {Days} days",
                postsDeleted, notificationsDeleted, retentionDays);
        }
    }
}
