using System.Text.Json;
using SocialAgent.Core.Models;

namespace SocialAgent.Core.Tests.Models;

[TestClass]
public class SocialNotificationTests
{
    [TestMethod]
    public void Serialize_LeavesOutEventBookkeeping()
    {
        // A2A skills and MCP tools serialize notifications as they are; these columns are only for
        // event cursors and must not change those responses.
        var json = JsonSerializer.Serialize(new SocialNotification
        {
            Id = "bluesky:1", ProviderId = "bluesky", PlatformNotificationId = "1", Type = "reply",
            FromHandle = "alice", CreatedAt = DateTimeOffset.UtcNow, StoredAt = DateTimeOffset.UtcNow, IsBackfill = true,
        });

        Assert.DoesNotContain("StoredAt", json);
        Assert.DoesNotContain("IsBackfill", json);
        StringAssert.Contains(json, "\"FromHandle\":\"alice\"");
    }
}
