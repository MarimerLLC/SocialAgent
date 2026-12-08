using System.Text.Json.Serialization;

namespace SocialAgent.Host.Mcp.Events;

[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
internal sealed partial class EventsJson : JsonSerializerContext;
