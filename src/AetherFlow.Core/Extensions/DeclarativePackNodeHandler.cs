using System.Numerics;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Extensions;

/// <summary>
/// Pure-Core <see cref="INodeHandler"/> executing a Tier 1 declarative JSON/IPC pack node.
/// Supports <c>call</c> and <c>startAndPoll</c> IPC modes, expression/template parameter resolution,
/// <c>SupportsCompletionCondition = true</c> (#26), missing-plugin <c>IPC_NOT_READY</c> faults,
/// and best-effort <c>cancelGate</c> cleanup on cancellation, timeout, or Emergency Stop.
/// </summary>
public sealed class DeclarativePackNodeHandler : INodeHandler
{
    private readonly PackManifest _pack;
    private readonly PackNodeManifest _nodeManifest;
    private readonly IIpcInvoker _ipc;

    public DeclarativePackNodeHandler(PackManifest pack, PackNodeManifest nodeManifest, IIpcInvoker ipc)
    {
        _pack = pack ?? throw new ArgumentNullException(nameof(pack));
        _nodeManifest = nodeManifest ?? throw new ArgumentNullException(nameof(nodeManifest));
        _ipc = ipc ?? throw new ArgumentNullException(nameof(ipc));
        Definition = BuildDefinition(pack, nodeManifest);
    }

    public string TypeId => Definition.TypeId;

    public NodeDefinition Definition { get; }

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var ipc = _nodeManifest.Ipc!;
        var outputKey = string.IsNullOrWhiteSpace(ipc.OutputKey) ? "result" : ipc.OutputKey.Trim();

        IReadOnlyList<IpcTypedArg> resolvedArgs;
        try
        {
            resolvedArgs = await ResolveArgsAsync(ipc.Args, ctx, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return NodeResult.Fault("IPC_ARG_ERROR", $"Failed to resolve IPC arguments for '{TypeId}': {ex.Message}");
        }

        // Dry-Run mode resolves expressions/args above, then simulates IPC without live actuation.
        if (ctx.Game is DryRunGameGateway)
        {
            ctx.Log("INFO", $"[DRY-RUN] Simulated IPC {ipc.Mode} '{ipc.Gate}' ({resolvedArgs.Count} arg(s)) -> {ipc.ReturnType}");
            return NodeResult.Next(outputs: new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
            {
                [outputKey] = DefaultDryRunReturnValue(ipc.ReturnType)
            });
        }

        if (!string.IsNullOrWhiteSpace(_pack.RequiredPlugin) && !_ipc.IsPluginLoaded(_pack.RequiredPlugin))
        {
            return NodeResult.Fault(
                "IPC_NOT_READY",
                $"Required plugin '{_pack.RequiredPlugin}' is not loaded for '{TypeId}'.");
        }

        WorkflowValue startResult;
        try
        {
            startResult = await _ipc.InvokeAsync(
                ipc.Gate,
                resolvedArgs,
                ipc.ReturnType,
                ipc.MainThread,
                ct).ConfigureAwait(false);
        }
        catch (IpcInvocationException ex)
        {
            return NodeResult.Fault(ex.ErrorCode, ex.Message);
        }
        catch (OperationCanceledException)
        {
            await TryInvokeCancelGateAsync(ipc, ctx.Time).ConfigureAwait(false);
            throw;
        }

        var outputs = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            [outputKey] = startResult
        };

        var isStartAndPoll = string.Equals(ipc.Mode, "startAndPoll", StringComparison.OrdinalIgnoreCase);
        if (!isStartAndPoll || ipc.Poll is not { } poll)
            return NodeResult.Next(outputs: outputs);

        try
        {
            if (!string.IsNullOrWhiteSpace(poll.WhenParamTrue))
            {
                var shouldPoll = await ctx.GetBoolParamAsync(poll.WhenParamTrue, true, ct).ConfigureAwait(false);
                if (!shouldPoll)
                    return NodeResult.Next(outputs: outputs);
            }

            var defaultInterval = Math.Clamp(poll.IntervalMs, PackManifest.MinPollIntervalMs, PackManifest.MaxPollIntervalMs);
            var intervalMs = defaultInterval;
            if (ctx.Node.Config.ContainsKey("pollIntervalMs"))
            {
                var paramInterval = (int)await ctx.GetIntParamAsync("pollIntervalMs", defaultInterval, ct).ConfigureAwait(false);
                intervalMs = Math.Clamp(paramInterval, PackManifest.MinPollIntervalMs, PackManifest.MaxPollIntervalMs);
            }

            IReadOnlyList<IpcTypedArg> pollArgs;
            try
            {
                pollArgs = await ResolveArgsAsync(poll.Args, ctx, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                await TryInvokeCancelGateAsync(ipc, ctx.Time).ConfigureAwait(false);
                return NodeResult.Fault("IPC_ARG_ERROR", $"Failed to resolve IPC poll arguments for '{TypeId}': {ex.Message}");
            }

            var polls = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                polls++;

                WorkflowValue pollVal;
                try
                {
                    pollVal = await _ipc.InvokeAsync(
                        poll.Gate,
                        pollArgs,
                        poll.ReturnType,
                        poll.MainThread,
                        ct).ConfigureAwait(false);
                }
                catch (IpcInvocationException ex)
                {
                    await TryInvokeCancelGateAsync(ipc, ctx.Time).ConfigureAwait(false);
                    return NodeResult.Fault(ex.ErrorCode, ex.Message);
                }

                if (ValuesMatch(pollVal, poll.UntilEquals))
                {
                    outputs["polls"] = WorkflowValue.FromInt(polls);
                    outputs["pollResult"] = pollVal;
                    return NodeResult.Next(outputs: outputs);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(intervalMs), ctx.Time, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await TryInvokeCancelGateAsync(ipc, ctx.Time).ConfigureAwait(false);
            throw;
        }
    }

    private async Task TryInvokeCancelGateAsync(PackIpcManifest ipc, TimeProvider time)
    {
        if (string.IsNullOrWhiteSpace(ipc.CancelGate))
            return;

        try
        {
            using var cancelTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(1), time);
            await _ipc.InvokeAsync(
                ipc.CancelGate,
                [],
                "void",
                ipc.CancelMainThread ?? ipc.MainThread,
                cancelTimeout.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup on abort/timeout; never mask the original cancellation or fault.
        }
    }

    private static bool ValuesMatch(WorkflowValue actual, WorkflowValue expected)
    {
        if (actual.Equals(expected))
            return true;
        if (actual.IsNumber && expected.IsNumber)
            return Math.Abs(actual.AsDouble() - expected.AsDouble()) <= 1e-9;
        return false;
    }

    private static WorkflowValue DefaultDryRunReturnValue(string? returnType) => (returnType ?? "void").Trim().ToLowerInvariant() switch
    {
        "bool" => WorkflowValue.FromBool(true),
        "byte" or "ushort" or "int" or "uint" or "long" => WorkflowValue.FromInt(0),
        "float" or "double" => WorkflowValue.FromDouble(0.0),
        "string" => WorkflowValue.FromString(string.Empty),
        "vec3" => WorkflowValue.FromJson("{\"x\":0,\"y\":0,\"z\":0}"),
        "vec3?" => WorkflowValue.Null,
        "vec3[]" => WorkflowValue.FromJson("[]"),
        "json" => WorkflowValue.FromJson("{}"),
        _ => WorkflowValue.Null
    };

    private static async Task<IReadOnlyList<IpcTypedArg>> ResolveArgsAsync(
        List<PackIpcArgManifest>? argSpecs,
        NodeExecutionContext ctx,
        CancellationToken ct)
    {
        if (argSpecs is null || argSpecs.Count == 0)
            return [];

        var result = new IpcTypedArg[argSpecs.Count];
        for (var i = 0; i < argSpecs.Count; i++)
        {
            var spec = argSpecs[i];
            var clrType = spec.ClrType.Trim().ToLowerInvariant();
            if (clrType is "vec3" or "vec3?")
            {
                if (spec.X is not null || spec.Y is not null || spec.Z is not null)
                {
                    var x = (float)await ResolveComponentDoubleAsync(spec.X, ctx, ct).ConfigureAwait(false);
                    var y = (float)await ResolveComponentDoubleAsync(spec.Y, ctx, ct).ConfigureAwait(false);
                    var z = (float)await ResolveComponentDoubleAsync(spec.Z, ctx, ct).ConfigureAwait(false);
                    var vec = new Vector3(x, y, z);
                    result[i] = new IpcTypedArg(clrType, clrType == "vec3?" ? (Vector3?)vec : vec);
                }
                else if (!string.IsNullOrWhiteSpace(spec.Param))
                {
                    var rawVal = await ctx.GetParamAsync(spec.Param, spec.Const ?? WorkflowValue.Null, ct).ConfigureAwait(false);
                    result[i] = new IpcTypedArg(clrType, PackManifestValidator.CoerceToClrValue(clrType, rawVal));
                }
                else
                {
                    var constVal = spec.Const ?? WorkflowValue.Null;
                    result[i] = new IpcTypedArg(clrType, PackManifestValidator.CoerceToClrValue(clrType, constVal));
                }
            }
            else if (!string.IsNullOrWhiteSpace(spec.Param))
            {
                var rawVal = await ctx.GetParamAsync(spec.Param, spec.Const ?? WorkflowValue.Null, ct).ConfigureAwait(false);
                result[i] = new IpcTypedArg(clrType, PackManifestValidator.CoerceToClrValue(clrType, rawVal));
            }
            else
            {
                var constVal = spec.Const ?? WorkflowValue.Null;
                result[i] = new IpcTypedArg(clrType, PackManifestValidator.CoerceToClrValue(clrType, constVal));
            }
        }
        return result;
    }

    private static async Task<double> ResolveComponentDoubleAsync(
        WorkflowValue? component,
        NodeExecutionContext ctx,
        CancellationToken ct)
    {
        if (component is not { } val || val.Kind == WorkflowValueKind.Null)
            return 0d;

        if (val.Kind == WorkflowValueKind.String)
        {
            var str = val.AsString().Trim();
            if (str.StartsWith('$') && str.Length > 1)
                return await ctx.GetDoubleParamAsync(str[1..], 0d, ct).ConfigureAwait(false);
            if (str.Contains("{{", StringComparison.Ordinal))
            {
                var resolved = await ctx.Expressions.ResolveValueAsync(val, ctx.CreateExpressionContext(), ct).ConfigureAwait(false);
                return resolved.AsDouble();
            }
        }

        return val.AsDouble();
    }

    public static NodeDefinition BuildDefinition(PackManifest pack, PackNodeManifest node)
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
            IReadOnlyList<ParameterOption>? options = p.Options is { Count: > 0 }
                ? p.Options.Select(static opt => new ParameterOption(opt, opt)).ToArray()
                : null;
            var normalizedDefault = PackManifestValidator.NormalizeDefaultValue(fieldType, p.DefaultValue, p.Options);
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
            : (!string.IsNullOrWhiteSpace(pack.Category) ? pack.Category! : pack.Name);

        var accent = !string.IsNullOrWhiteSpace(node.AccentColor)
            ? node.AccentColor!
            : (!string.IsNullOrWhiteSpace(pack.AccentColor) ? pack.AccentColor! : "#06b6d4");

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
