using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Extensions;

public sealed record IpcTypedArg(string ClrType, object? Value);

/// <summary>
/// Pure-Core exception raised by <see cref="IIpcInvoker"/> implementations when an IPC call fails.
/// Isolates <c>AetherFlow.Core</c> from Dalamud IPC exception types.
/// </summary>
public sealed class IpcInvocationException : Exception
{
    public IpcInvocationException(string errorCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = string.IsNullOrWhiteSpace(errorCode) ? "IPC_ERROR" : errorCode;
    }

    public string ErrorCode { get; }
}

/// <summary>
/// Pure-Core abstraction over Dalamud IPC invocation used by Tier 1 declarative packs
/// and Tier 3 standalone addons.
/// </summary>
public interface IIpcInvoker
{
    bool IsPluginLoaded(string pluginInternalName);

    Task<WorkflowValue> InvokeAsync(
        string gateName,
        IReadOnlyList<IpcTypedArg> args,
        string returnType,
        bool runOnMainThread,
        CancellationToken ct);
}

public sealed record IpcBatchFieldCall(string Key, string GateName, string ReturnType);

/// <summary>
/// Optional batch-capable extension of <see cref="IIpcInvoker"/> that executes all fields of a
/// state provider inside a single <c>MainThreadMicroDispatcher</c> op to respect frame budgets.
/// </summary>
public interface IBatchIpcInvoker : IIpcInvoker
{
    Task<IReadOnlyDictionary<string, WorkflowValue>> InvokeBatchAsync(
        IReadOnlyList<IpcBatchFieldCall> calls,
        bool runOnMainThread,
        CancellationToken ct);

    void InvalidatePluginCache() { }

    void ClearDelegateCache() { }
}

public sealed record ExternalStateFieldDescriptor(
    string Key,
    string Label,
    string ReturnType,
    WorkflowValue DefaultValue,
    string? Description = null);

public sealed record ExternalNamespaceManifest(
    string NamespaceId,
    string Label,
    string OwnerId,
    IReadOnlyList<ExternalStateFieldDescriptor> Fields,
    string? RequiredPlugin = null,
    int PollIntervalMs = 500);

public sealed record ExternalNamespaceState(
    string NamespaceId,
    string Label,
    string OwnerId,
    string Status,
    IReadOnlyDictionary<string, WorkflowValue> Values,
    DateTimeOffset UpdatedAtUtc,
    string? LastError = null);

/// <summary>
/// Thread-safe registry and lock-free snapshot store for third-party Game State namespaces
/// backing <c>ext.&lt;namespace&gt;.&lt;field&gt;</c> expressions and UI panels.
/// </summary>
public interface IExternalStateStore
{
    IReadOnlyDictionary<string, ExternalNamespaceState> LatestStates { get; }

    /// <summary>
    /// Cached immutable map suitable for direct assignment to <c>GameStateSnapshot.ExtensionValues</c>
    /// with zero per-frame allocations when values are unchanged. Null when no namespaces are registered.
    /// </summary>
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorkflowValue>>? LatestValueMap { get; }

    IReadOnlyList<ExpressionSymbolDescriptor> GetDescriptors();

    event Action? SchemaChanged;

    bool TryRegisterNamespace(ExternalNamespaceManifest manifest, out string? error);

    void UpdateValues(
        string namespaceId,
        IReadOnlyDictionary<string, WorkflowValue> values,
        string status,
        string? error = null);

    void UnregisterNamespace(string namespaceId);
}

public sealed record ExtensionSummary(
    string Id,
    string Name,
    string Version,
    string Tier,
    string Status,
    string? RequiredPlugin,
    int NodeCount,
    int StateFieldCount,
    IReadOnlyList<string> StateNamespaces,
    string? SourceFile = null,
    string? Error = null);

/// <summary>
/// Extension host surface consumed by <c>LocalWebBridge</c> RPCs and ImGui Settings
/// without coupling either UI layer to Dalamud IPC details.
/// </summary>
public interface IExtensionHost
{
    string PacksDirectory { get; }

    IReadOnlyList<ExtensionSummary> ListExtensions();

    IReadOnlyList<ExtensionSummary> ReloadPacks();

    IReadOnlyList<SamplePackInfo> ListSamplePacks() => SamplePackCatalog.GetSamples();

    PackInstallResult InstallSamplePack(string packId, bool overwrite = false)
        => throw new NotSupportedException("Sample pack installation is not supported by this extension host.");

    PackInstallResult ImportPackJson(string rawJson, bool overwrite = false)
        => throw new NotSupportedException("Pack import is not supported by this extension host.");

    event Action? ExtensionsChanged;
}
