using System.Buffers.Text;
using System.Globalization;
using System.Text;
using SocialAgent.Data.Repositories;

namespace SocialAgent.Host.Mcp.Events;

/// <summary>
/// Event cursors: an opaque string for a <see cref="NotificationPosition"/>. Cursors are durable,
/// so a client that comes back after a restart (its or ours) resumes where it left off.
/// </summary>
internal static class EventCursor
{
    private const string Prefix = "c1.";

    /// <summary>Before every stored notification.</summary>
    public static NotificationPosition Origin { get; } = new(new DateTimeOffset(0, TimeSpan.Zero), string.Empty);

    public static string Encode(NotificationPosition position)
    {
        var raw = $"{position.StoredAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}|{position.Id}";
        return Prefix + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(raw));
    }

    public static bool TryDecode(string cursor, out NotificationPosition position)
    {
        position = default;
        if (!cursor.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }
        try
        {
            var raw = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor.AsSpan(Prefix.Length)));
            var bar = raw.IndexOf('|');
            if (bar < 0 || !long.TryParse(raw.AsSpan(0, bar), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < 0 || ticks > DateTimeOffset.MaxValue.UtcTicks)
            {
                return false;
            }
            position = new NotificationPosition(new DateTimeOffset(ticks, TimeSpan.Zero), raw[(bar + 1)..]);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
