using System.Security.Cryptography;
using System.Text;

namespace SocialAgent.Host.Mcp.Events.Webhooks;

/// <summary>Standard Webhooks signing, as SEP-3415 requires for every webhook POST.</summary>
internal static class WebhookSignature
{
    private const string SecretPrefix = "whsec_";

    /// <summary>
    /// The key bytes of a <c>whsec_</c> secret: base64 of 24 to 64 random bytes. Null if
    /// <paramref name="secret"/> isn't one.
    /// </summary>
    public static byte[]? ParseSecret(string? secret)
    {
        if (secret is null || !secret.StartsWith(SecretPrefix, StringComparison.Ordinal))
        {
            return null;
        }
        try
        {
            var key = Convert.FromBase64String(secret[SecretPrefix.Length..]);
            return key.Length is >= 24 and <= 64 ? key : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary><c>v1,</c> plus base64 HMAC-SHA256 over <c>id.timestamp.body</c>.</summary>
    public static string Sign(byte[] key, string webhookId, long timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes($"{webhookId}.{timestamp}.");
        var content = new byte[prefix.Length + body.Length];
        prefix.CopyTo(content, 0);
        body.CopyTo(content.AsSpan(prefix.Length));
        return "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, content));
    }

    /// <summary>A <c>webhook-id</c>: unique per message, never derived from the event id.</summary>
    public static string NewMessageId(string? controlType = null) =>
        (controlType is null ? "msg_" : $"msg_{controlType}_") + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
}
