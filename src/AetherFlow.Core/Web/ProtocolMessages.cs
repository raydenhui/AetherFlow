using System.Text.Json;

namespace AetherFlow.Core.Web;

public sealed record RpcRequest(string? Id, string Method, JsonElement? Params);

public sealed record RpcResponse(string? Id, bool Ok, object? Result = null, string? Error = null);

public sealed record ServerPushEvent(string Event, object Payload);
