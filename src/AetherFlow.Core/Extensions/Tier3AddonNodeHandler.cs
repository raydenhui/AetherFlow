using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Extensions;

/// <summary>
/// Pure-Core <see cref="INodeHandler"/> executing a Tier 3 standalone Dalamud addon node
/// via non-blocking <c>{ipcPrefix}.Start(execId, json)</c> / <c>.Poll(execId)</c> / <c>.Cancel(execId)</c>.
/// Runs off-thread by default (<c>mainThread: false</c>), supports opt-in <c>mainThread: true</c>
/// micro-dispatch routing, enables <c>SupportsCompletionCondition = true</c>, simulates cleanly
/// in Dry-Run mode, and notifies orphan cleanup on <c>IPC_NOT_READY</c>.
/// </summary>
public sealed class Tier3AddonNodeHandler : INodeHandler
{
    private readonly Tier3AddonManifest _addon;
    private readonly Tier3AddonNodeManifest _nodeManifest;
    private readonly ITier3AddonTransport _transport;
    private readonly Action<string>? _onOrphanDetected;
    private readonly HashSet<string> _validOutputPorts;
    private readonly string _primaryOutputPort;

    public Tier3AddonNodeHandler(
        Tier3AddonManifest addon,
        Tier3AddonNodeManifest nodeManifest,
        ITier3AddonTransport transport,
        Action<string>? onOrphanDetected = null)
    {
        _addon = addon ?? throw new ArgumentNullException(nameof(addon));
        _nodeManifest = nodeManifest ?? throw new ArgumentNullException(nameof(nodeManifest));
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _onOrphanDetected = onOrphanDetected;
        Definition = BuildDefinition(addon, nodeManifest);
        _validOutputPorts = new HashSet<string>(Definition.ExecOutputs.Select(static p => p.Id), StringComparer.Ordinal);
        _primaryOutputPort = Definition.ExecOutputs.FirstOrDefault(static p => !string.Equals(p.Id, "exec.error", StringComparison.Ordinal))?.Id
            ?? Definition.ExecOutputs[0].Id;
    }

    public string TypeId => Definition.TypeId;

    public NodeDefinition Definition { get; }

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var resolvedParams = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        try
        {
            foreach (var p in Definition.Parameters)
            {
                resolvedParams[p.Key] = await ctx.GetParamAsync(p.Key, p.DefaultValue, ct).ConfigureAwait(false);
            }
            foreach (var (k, rawVal) in ctx.Node.Config)
            {
                if (!resolvedParams.ContainsKey(k))
                    resolvedParams[k] = await ctx.Expressions.ResolveValueAsync(rawVal, ctx.CreateExpressionContext(), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return NodeResult.Fault("ADDON_ARG_ERROR", $"Failed to resolve parameters for '{TypeId}': {ex.Message}");
        }

        // Dry-Run mode resolves expressions/params above, then simulates execution with zero live IPC calls.
        if (ctx.Game is DryRunGameGateway)
        {
            ctx.Log("INFO", $"[DRY-RUN] Simulated Tier 3 addon '{TypeId}' ({_addon.IpcPrefix}.Start, {resolvedParams.Count} param(s))");
            return NodeResult.Next(_primaryOutputPort, new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                ["simulated"] = WorkflowValue.FromBool(true)
            });
        }

        if (!_transport.IsPluginLoaded(_addon.PluginInternalName))
        {
            _onOrphanDetected?.Invoke(_addon.AddonId);
            return NodeResult.Fault(
                "IPC_NOT_READY",
                $"Addon plugin '{_addon.PluginInternalName}' is not loaded for '{TypeId}'.");
        }

        var execId = Guid.NewGuid().ToString("N");
        var varsSnapshot = _nodeManifest.IncludeVariables
            ? new Dictionary<string, WorkflowValue>(ctx.Variables, StringComparer.Ordinal)
            : new Dictionary<string, WorkflowValue>(0, StringComparer.Ordinal);
        var request = new Tier3AddonExecuteRequest(execId, TypeId, ctx.Node.Id, resolvedParams, varsSnapshot);
        var requestJson = WorkflowJson.Serialize(request);

        var runOnMainThread = _nodeManifest.MainThread;
        var started = false;

        try
        {
            var startRaw = await _transport.InvokeStartAsync(_addon.IpcPrefix, execId, requestJson, runOnMainThread, ct).ConfigureAwait(false);
            started = true;

            var envelope = ParseEnvelope(startRaw, out var parseErr);
            if (envelope is null)
            {
                await TryCancelBestEffortAsync(execId, runOnMainThread, ctx.Time).ConfigureAwait(false);
                return NodeResult.Fault("ADDON_PROTOCOL_ERROR", $"Invalid Start response from '{TypeId}': {parseErr}");
            }

            if (TryResolveTerminalEnvelope(envelope, out var startTerminal))
                return startTerminal;

            var pollIntervalMs = Math.Clamp(
                _nodeManifest.PollIntervalMs,
                Tier3AddonManifest.MinPollIntervalMs,
                Tier3AddonManifest.MaxPollIntervalMs);
            var polls = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromMilliseconds(pollIntervalMs), ctx.Time, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                polls++;

                var pollRaw = await _transport.InvokePollAsync(_addon.IpcPrefix, execId, runOnMainThread, ct).ConfigureAwait(false);
                var pollEnv = ParseEnvelope(pollRaw, out var pollErr);
                if (pollEnv is null)
                {
                    await TryCancelBestEffortAsync(execId, runOnMainThread, ctx.Time).ConfigureAwait(false);
                    return NodeResult.Fault("ADDON_PROTOCOL_ERROR", $"Invalid Poll response from '{TypeId}': {pollErr}");
                }

                if (TryResolveTerminalEnvelope(pollEnv, out var pollTerminal, polls))
                    return pollTerminal;
            }
        }
        catch (OperationCanceledException)
        {
            await TryCancelBestEffortAsync(execId, runOnMainThread, ctx.Time).ConfigureAwait(false);
            throw;
        }
        catch (IpcInvocationException ex)
        {
            if (string.Equals(ex.ErrorCode, "IPC_NOT_READY", StringComparison.OrdinalIgnoreCase))
                _onOrphanDetected?.Invoke(_addon.AddonId);
            else if (started)
                await TryCancelBestEffortAsync(execId, runOnMainThread, ctx.Time).ConfigureAwait(false);

            return NodeResult.Fault(ex.ErrorCode, ex.Message);
        }
    }

    private bool TryResolveTerminalEnvelope(Tier3AddonExecuteEnvelope env, out NodeResult result, int? polls = null)
    {
        var status = (env.Status ?? string.Empty).Trim().ToLowerInvariant();
        if (status == "running")
        {
            result = default;
            return false;
        }

        var outputs = env.Outputs is not null
            ? new Dictionary<string, WorkflowValue>(env.Outputs, StringComparer.Ordinal)
            : new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
        if (polls is > 0 && !outputs.ContainsKey("polls"))
            outputs["polls"] = WorkflowValue.FromInt(polls.Value);

        if (status == "completed")
        {
            var targetPort = string.IsNullOrWhiteSpace(env.NextPort) ? _primaryOutputPort : env.NextPort.Trim();
            if (!_validOutputPorts.Contains(targetPort))
            {
                result = NodeResult.Fault(
                    "ADDON_INVALID_PORT",
                    $"Addon node '{TypeId}' returned undeclared output port '{targetPort}'.",
                    outputs);
                return true;
            }

            result = NodeResult.Next(targetPort, outputs);
            return true;
        }

        if (status == "faulted")
        {
            var code = string.IsNullOrWhiteSpace(env.ErrorCode) ? "ADDON_FAULT" : env.ErrorCode.Trim();
            var msg = string.IsNullOrWhiteSpace(env.ErrorMessage) ? $"Addon node '{TypeId}' faulted." : env.ErrorMessage;
            result = NodeResult.Fault(code, msg, outputs);
            return true;
        }

        result = NodeResult.Fault(
            "ADDON_PROTOCOL_ERROR",
            $"Addon node '{TypeId}' returned unknown status '{env.Status}' (expected 'running', 'completed', or 'faulted').",
            outputs);
        return true;
    }

    private static Tier3AddonExecuteEnvelope? ParseEnvelope(string? rawJson, out string? error)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            error = "Empty JSON envelope.";
            return null;
        }

        if (Encoding.UTF8.GetByteCount(rawJson) > Tier3AddonManifest.MaxExecuteResponseBytes)
        {
            error = $"Response exceeds maximum size of {Tier3AddonManifest.MaxExecuteResponseBytes} bytes.";
            return null;
        }

        try
        {
            var env = WorkflowJson.Deserialize<Tier3AddonExecuteEnvelope>(rawJson);
            if (env is null || string.IsNullOrWhiteSpace(env.Status))
            {
                error = "Missing 'status' property.";
                return null;
            }

            if ((env.Outputs?.Count ?? 0) > Tier3AddonManifest.MaxOutputKeys)
            {
                error = $"Response outputs exceed maximum of {Tier3AddonManifest.MaxOutputKeys} keys.";
                return null;
            }

            error = null;
            return env;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return null;
        }
    }

    private async Task TryCancelBestEffortAsync(string execId, bool runOnMainThread, TimeProvider time)
    {
        try
        {
            using var cancelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1), time);
            await _transport.InvokeCancelAsync(_addon.IpcPrefix, execId, runOnMainThread, cancelTimeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cancellation must never mask the original abort, timeout, or fault.
        }
    }

    public static NodeDefinition BuildDefinition(Tier3AddonManifest addon, Tier3AddonNodeManifest node)
    {
        var rawInputs = node.ExecInputs ?? [];
        var inputs = rawInputs.Count > 0
            ? rawInputs.Select(static p => new PortDefinition(p.Id.Trim(), string.IsNullOrWhiteSpace(p.Label) ? p.Id.Trim() : p.Label.Trim())).ToArray()
            : [new PortDefinition("exec.in", "In")];

        var rawOutputs = node.ExecOutputs ?? [];
        var outputs = rawOutputs.Count > 0
            ? rawOutputs.Select(static p => new PortDefinition(p.Id.Trim(), string.IsNullOrWhiteSpace(p.Label) ? p.Id.Trim() : p.Label.Trim())).ToArray()
            : [new PortDefinition("exec.out", "Out"), new PortDefinition("exec.error", "OnError")];

        var rawParams = node.Parameters ?? [];
        var parameters = new ParameterDefinition[rawParams.Count];
        for (var i = 0; i < rawParams.Count; i++)
        {
            var p = rawParams[i];
            if (!PackManifestValidator.TryParseFieldType(p.FieldType, out var fieldType))
                fieldType = ParameterFieldType.String;
            IReadOnlyList<ParameterOption>? options = p.Options is { Count: > 0 } ? p.Options.ToArray() : null;
            var optionValues = options?.Select(static o => o.Value).ToArray();
            var normalizedDefault = PackManifestValidator.NormalizeDefaultValue(fieldType, p.DefaultValue, optionValues);
            parameters[i] = new ParameterDefinition(
                Key: p.Key,
                Label: string.IsNullOrWhiteSpace(p.Label) ? p.Key : p.Label,
                FieldType: fieldType,
                DefaultValue: normalizedDefault,
                AllowExpression: p.AllowExpression,
                Description: p.Description ?? p.HelpText,
                Options: options,
                VisibleWhen: p.VisibleWhen);
        }

        var category = !string.IsNullOrWhiteSpace(node.Category)
            ? node.Category!
            : (!string.IsNullOrWhiteSpace(addon.Category) ? addon.Category! : addon.DisplayName);

        var accent = !string.IsNullOrWhiteSpace(node.AccentColor)
            ? node.AccentColor!
            : (!string.IsNullOrWhiteSpace(addon.AccentColor) ? addon.AccentColor! : "#8b5cf6");

        return new NodeDefinition(
            TypeId: node.TypeId.Trim(),
            DisplayName: node.DisplayName.Trim(),
            Category: category.Trim(),
            Description: node.Description ?? string.Empty,
            AccentColor: accent.Trim(),
            ExecInputs: inputs,
            ExecOutputs: outputs,
            Parameters: parameters,
            SupportsCompletionCondition: true);
    }
}
