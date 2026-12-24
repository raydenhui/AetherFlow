using System.Text.Json;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Web;

public sealed record RpcRequest(string? Id, string Method, JsonElement? Params);

public sealed record RpcResponse(string? Id, bool Ok, object? Result = null, string? Error = null);

public sealed record ServerPushEvent(string Event, object Payload);

public sealed record WorkflowValidationResponse(
    IReadOnlyList<ValidationIssue> SaveIssues,
    IReadOnlyList<ValidationIssue> RunIssues,
    bool CanSave,
    bool CanRun);
