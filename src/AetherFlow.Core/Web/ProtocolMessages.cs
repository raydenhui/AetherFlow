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

public sealed record WorkflowListItem(
    string Id,
    string Name,
    string Description,
    int NodeCount,
    int EdgeCount,
    int ExposedVarCount,
    IReadOnlyList<string> RequiredPacks,
    DateTimeOffset? UpdatedAtUtc,
    string HealthStatus,
    bool CanSave,
    bool CanRun,
    int ErrorCount,
    int WarningCount,
    string? FirstIssueMessage,
    string? FirstIssueSeverity);

public sealed record RemoteDeviceSnapshot(
    string DeviceId,
    string Label,
    string RemoteIp,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset LastSeenUtc,
    bool IsConnected,
    bool Persistent);

public sealed record ActivePairingCodeInfo(
    string Url,
    DateTimeOffset ExpiresAtUtc,
    int RemainingSeconds);

public sealed record RemotePairingCodeResponse(
    string Code,
    string Url,
    DateTimeOffset ExpiresAtUtc,
    int TtlSeconds,
    string QrSvg,
    int QrSize);

public sealed record RemoteStatusSnapshot(
    bool Enabled,
    bool IsRunning,
    string? BindAddress,
    int BoundPort,
    string? RemoteUrl,
    string? LastError,
    bool AllowTriggerArming,
    bool AllowDebugStep,
    bool PersistPairedDevices,
    ActivePairingCodeInfo? ActivePairing,
    IReadOnlyList<RemoteDeviceSnapshot> Devices);

public sealed record RemoteSessionInfo(
    string Scope,
    string? DeviceId,
    string? Label,
    string Language,
    string Theme,
    bool AllowTriggerArming,
    bool AllowDebugStep,
    int BoundPort);

