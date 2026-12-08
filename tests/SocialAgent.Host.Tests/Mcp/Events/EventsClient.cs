#pragma warning disable MCPEXP002 // Mcp-Name for events/* goes through RoutingName, which the SDK marks for evaluation.
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace SocialAgent.Host.Tests.Mcp.Events;

/// <summary>Raw Events extension requests: the SDK client has no helpers for them.</summary>
internal static class EventsClient
{
    public const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";

    /// <summary>Sends <paramref name="method"/> with the Mcp-Name header the spec requires, and returns the result.</summary>
    public static async Task<JsonObject> CallAsync(this McpClient client, string method, JsonObject parameters)
    {
        var request = new JsonRpcRequest
        {
            Method = method,
            Params = parameters,
            Context = parameters["name"] is JsonValue name ? new JsonRpcMessageContext { RoutingName = name.GetValue<string>() } : null,
        };
        var response = await client.SendRequestAsync(request);
        return response.Result!.AsObject();
    }

    /// <summary>The JSON-RPC error code <see cref="CallAsync"/> fails with.</summary>
    public static async Task<McpProtocolException> FailsAsync(this McpClient client, string method, JsonObject parameters) =>
        await Assert.ThrowsExactlyAsync<McpProtocolException>(() => client.CallAsync(method, parameters));

    public static JsonObject Poll(string name, string? cursor, JsonObject? arguments = null) => new()
    {
        ["name"] = name,
        ["arguments"] = arguments,
        ["cursor"] = cursor,
    };

    public static JsonObject Subscribe(string name, string url, string? cursor = null, JsonObject? arguments = null, string secret = Secret) => new()
    {
        ["name"] = name,
        ["arguments"] = arguments,
        ["delivery"] = new JsonObject { ["mode"] = "webhook", ["url"] = url, ["secret"] = secret },
        ["cursor"] = cursor,
    };
}
