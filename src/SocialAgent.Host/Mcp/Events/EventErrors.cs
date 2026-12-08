using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace SocialAgent.Host.Mcp.Events;

/// <summary>The Events extension's JSON-RPC errors (SEP-3415, "Error Handling").</summary>
internal static class EventErrors
{
    public const int NotFoundCode = -32023;
    public const int ForbiddenCode = -32024;
    public const int ResourceExhaustedCode = -32025;
    public const int UnsupportedCode = -32026;
    public const int CallbackEndpointErrorCode = -32027;

    public static McpProtocolException InvalidParams(string message) => new(message, McpErrorCode.InvalidParams);

    public static McpProtocolException UnknownEvent(string name) =>
        Create(NotFoundCode, $"No event named '{name}'. Call events/list for the event types.", ("kind", "event"));

    public static McpProtocolException UnknownSubscription() =>
        Create(NotFoundCode, "No webhook subscription matches that name, arguments and URL.", ("kind", "subscription"));

    public static McpProtocolException Forbidden(string message) => Create(ForbiddenCode, message);

    public static McpProtocolException ResourceExhausted(string limit, int max) =>
        Create(ResourceExhaustedCode, $"Too many {limit}: at most {max}.", ("limit", limit), ("max", max));

    public static McpProtocolException Unsupported(string feature, string value) =>
        Create(UnsupportedCode, $"Unsupported {feature}: {value}.", ("feature", feature), ("value", value));

    public static McpProtocolException CallbackEndpointError(string reason) =>
        Create(CallbackEndpointErrorCode, $"The callback URL failed verification ({reason}).", ("reason", reason));

    private static McpProtocolException Create(int code, string message, params (string Key, object Value)[] data)
    {
        var exception = new McpProtocolException(message, (McpErrorCode)code);
        foreach (var (key, value) in data)
        {
            // JsonElements go through the SDK as-is, whatever its serializer options know about.
            exception.Data[key] = value switch
            {
                string s => JsonSerializer.SerializeToElement(s, EventsJson.Default.String),
                int i => JsonSerializer.SerializeToElement(i, EventsJson.Default.Int32),
                _ => throw new ArgumentException("Unsupported error data type.", nameof(data)),
            };
        }
        return exception;
    }
}
