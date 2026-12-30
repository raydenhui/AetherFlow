using System.Linq.Expressions;
using System.Reflection;
using AetherFlow.Core.Extensions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;
using Dalamud.Plugin.Ipc.Exceptions;

namespace AetherFlow.Plugin.Extensions;

/// <summary>
/// Pure-managed Dalamud IPC invoker backing Tier 1 declarative JSON/IPC packs.
/// Resolves <c>IDalamudPluginInterface.GetIpcSubscriber&lt;...&gt;</c> via reflection once per unique
/// <c>(gateName, argTypes, returnType)</c>, compiles a strongly-typed delegate, routes
/// <c>mainThread: true</c> calls through <see cref="MainThreadMicroDispatcher"/> (with
/// <c>RunContinuationsAsynchronously</c>), and converts Dalamud IPC errors into <see cref="IpcInvocationException"/>.
/// </summary>
public sealed class DalamudDynamicIpcInvoker : IBatchIpcInvoker
{
    private readonly record struct GateCacheKey(string GateName, string ArgTypesKey, string ReturnType);

    private static readonly long PluginCacheTtlTicks = Stopwatch.Frequency; // 1 second

    private readonly IDalamudPluginInterface _pluginInterface;
    private readonly MainThreadMicroDispatcher _dispatcher;
    private readonly ConcurrentDictionary<GateCacheKey, Func<object?[], object?>> _delegateCache = new();
    private readonly object _pluginCacheLock = new();
    private HashSet<string> _loadedPluginNames = new(StringComparer.OrdinalIgnoreCase);
    private long _pluginCacheExpiresAt;

    public DalamudDynamicIpcInvoker(IDalamudPluginInterface pluginInterface, MainThreadMicroDispatcher dispatcher)
    {
        _pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    internal int DelegateCacheCount => _delegateCache.Count;

    public void InvalidatePluginCache()
        => Volatile.Write(ref _pluginCacheExpiresAt, 0);

    public void ClearDelegateCache()
        => _delegateCache.Clear();

    public bool IsPluginLoaded(string pluginInternalName)
    {
        if (string.IsNullOrWhiteSpace(pluginInternalName))
            return true;

        var now = Stopwatch.GetTimestamp();
        var loaded = Volatile.Read(ref _loadedPluginNames);
        if (now >= Volatile.Read(ref _pluginCacheExpiresAt))
            loaded = RefreshLoadedPlugins(now);

        return loaded.Contains(pluginInternalName.Trim());
    }

    private HashSet<string> RefreshLoadedPlugins(long now)
    {
        lock (_pluginCacheLock)
        {
            if (now < Volatile.Read(ref _pluginCacheExpiresAt))
                return Volatile.Read(ref _loadedPluginNames);

            var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in _pluginInterface.InstalledPlugins)
                {
                    if (p.IsLoaded && !string.IsNullOrWhiteSpace(p.InternalName))
                        next.Add(p.InternalName.Trim());
                }
            }
            catch
            {
                // Treat query errors conservatively as empty loaded set.
            }

            Volatile.Write(ref _loadedPluginNames, next);
            Volatile.Write(ref _pluginCacheExpiresAt, now + PluginCacheTtlTicks);
            return next;
        }
    }

    public Task<WorkflowValue> InvokeAsync(
        string gateName,
        IReadOnlyList<IpcTypedArg> args,
        string returnType,
        bool runOnMainThread,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gateName);
        ct.ThrowIfCancellationRequested();

        var argList = args ?? [];
        var argTypeNames = new string[argList.Count];
        var argValues = new object?[argList.Count];
        for (var i = 0; i < argList.Count; i++)
        {
            argTypeNames[i] = argList[i].ClrType;
            argValues[i] = argList[i].Value;
        }

        Func<object?[], object?> compiled;
        try
        {
            compiled = GetOrCompileDelegate(gateName, argTypeNames, returnType);
        }
        catch (Exception ex)
        {
            return Task.FromException<WorkflowValue>(ex);
        }

        if (runOnMainThread)
        {
            return _dispatcher.DispatchAsync(() => InvokeCore(gateName, compiled, argValues, returnType), ct);
        }

        try
        {
            return Task.FromResult(InvokeCore(gateName, compiled, argValues, returnType));
        }
        catch (Exception ex)
        {
            return Task.FromException<WorkflowValue>(ex);
        }
    }

    public Task<IReadOnlyDictionary<string, WorkflowValue>> InvokeBatchAsync(
        IReadOnlyList<IpcBatchFieldCall> calls,
        bool runOnMainThread,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(calls);
        ct.ThrowIfCancellationRequested();

        if (calls.Count == 0)
        {
            IReadOnlyDictionary<string, WorkflowValue> empty = new Dictionary<string, WorkflowValue>(0, StringComparer.OrdinalIgnoreCase);
            return Task.FromResult(empty);
        }

        var compiledCalls = new (IpcBatchFieldCall Call, Func<object?[], object?> Delegate)[calls.Count];
        try
        {
            for (var i = 0; i < calls.Count; i++)
            {
                var call = calls[i];
                compiledCalls[i] = (call, GetOrCompileDelegate(call.GateName, [], call.ReturnType));
            }
        }
        catch (Exception ex)
        {
            return Task.FromException<IReadOnlyDictionary<string, WorkflowValue>>(ex);
        }

        if (runOnMainThread)
        {
            // Batch ALL fields of a state provider into 1 single MainThreadMicroDispatcher op.
            return _dispatcher.DispatchAsync<IReadOnlyDictionary<string, WorkflowValue>>(
                () => ExecuteBatchCore(compiledCalls),
                ct);
        }

        try
        {
            return Task.FromResult<IReadOnlyDictionary<string, WorkflowValue>>(ExecuteBatchCore(compiledCalls));
        }
        catch (Exception ex)
        {
            return Task.FromException<IReadOnlyDictionary<string, WorkflowValue>>(ex);
        }
    }

    internal Func<object?[], object?> GetOrCompileDelegate(
        string gateName,
        IReadOnlyList<string> argClrTypes,
        string returnType)
    {
        var normalizedRet = (returnType ?? "void").Trim().ToLowerInvariant();
        var argKey = argClrTypes.Count == 0
            ? string.Empty
            : string.Join(',', argClrTypes.Select(static t => t.Trim().ToLowerInvariant()));
        var key = new GateCacheKey(gateName, argKey, normalizedRet);

        return _delegateCache.GetOrAdd(key, _ => CompileGateDelegate(gateName, argClrTypes, normalizedRet));
    }

    internal static Dictionary<string, WorkflowValue> ExecuteBatchCore(
        (IpcBatchFieldCall Call, Func<object?[], object?> Delegate)[] compiledCalls)
    {
        var values = new Dictionary<string, WorkflowValue>(compiledCalls.Length, StringComparer.OrdinalIgnoreCase);
        var emptyArgs = Array.Empty<object?>();
        for (var i = 0; i < compiledCalls.Length; i++)
        {
            var (call, del) = compiledCalls[i];
            values[call.Key] = InvokeCore(call.GateName, del, emptyArgs, call.ReturnType);
        }
        return values;
    }

    internal static WorkflowValue InvokeCore(
        string gateName,
        Func<object?[], object?> compiled,
        object?[] argValues,
        string returnType)
    {
        try
        {
            var raw = compiled(argValues);
            return PackManifestValidator.CoerceFromClrValue(returnType, raw);
        }
        catch (IpcNotReadyError ex)
        {
            throw new IpcInvocationException("IPC_NOT_READY", $"IPC gate '{gateName}' is not ready: {ex.Message}", ex);
        }
        catch (IpcError ex)
        {
            throw new IpcInvocationException("IPC_ERROR", $"IPC gate '{gateName}' failed: {ex.Message}", ex);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is IpcNotReadyError notReady)
        {
            throw new IpcInvocationException("IPC_NOT_READY", $"IPC gate '{gateName}' is not ready: {notReady.Message}", notReady);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is IpcError ipcErr)
        {
            throw new IpcInvocationException("IPC_ERROR", $"IPC gate '{gateName}' failed: {ipcErr.Message}", ipcErr);
        }
    }

    private Func<object?[], object?> CompileGateDelegate(
        string gateName,
        IReadOnlyList<string> argClrTypes,
        string normalizedReturnType)
    {
        var isVoid = normalizedReturnType == "void";
        var retType = isVoid ? typeof(object) : ResolveClrType(normalizedReturnType);
        var argTypes = new Type[argClrTypes.Count];
        for (var i = 0; i < argClrTypes.Count; i++)
            argTypes[i] = ResolveClrType(argClrTypes[i]);

        // IDalamudPluginInterface.GetIpcSubscriber<T1..Tn, TRet>(string name) has (argCount + 1) generic parameters.
        var genericArgTypes = new Type[argTypes.Length + 1];
        Array.Copy(argTypes, genericArgTypes, argTypes.Length);
        genericArgTypes[^1] = retType;

        var openMethod = typeof(IDalamudPluginInterface)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m =>
                m.Name == nameof(IDalamudPluginInterface.GetIpcSubscriber) &&
                m.IsGenericMethodDefinition &&
                m.GetGenericArguments().Length == genericArgTypes.Length &&
                m.GetParameters().Length == 1)
            ?? throw new IpcInvocationException(
                "IPC_TYPE_ERROR",
                $"Unsupported IPC arity ({argTypes.Length} arguments) for gate '{gateName}'.");

        var closedMethod = openMethod.MakeGenericMethod(genericArgTypes);
        var subscriber = closedMethod.Invoke(_pluginInterface, [gateName])
            ?? throw new IpcInvocationException("IPC_NOT_READY", $"Could not resolve IPC subscriber for '{gateName}'.");

        var subscriberInterfaceType = closedMethod.ReturnType;
        var invokeMethodName = isVoid ? "InvokeAction" : "InvokeFunc";
        var invokeMethod = subscriberInterfaceType.GetMethod(invokeMethodName, argTypes)
            ?? subscriber.GetType().GetMethod(invokeMethodName, argTypes)
            ?? throw new IpcInvocationException(
                "IPC_TYPE_ERROR",
                $"IPC subscriber for '{gateName}' does not expose '{invokeMethodName}' with {argTypes.Length} matching argument(s).");

        // Compile Expression<Func<object?[], object?>> once so runtime calls avoid MethodInfo.Invoke overhead.
        var argsParam = Expression.Parameter(typeof(object?[]), "args");
        var callArgs = new Expression[argTypes.Length];
        for (var i = 0; i < argTypes.Length; i++)
        {
            var elem = Expression.ArrayIndex(argsParam, Expression.Constant(i));
            callArgs[i] = Expression.Convert(elem, argTypes[i]);
        }

        var instanceExpr = Expression.Constant(subscriber, invokeMethod.DeclaringType ?? subscriberInterfaceType);
        var callExpr = Expression.Call(instanceExpr, invokeMethod, callArgs);
        Expression body = isVoid
            ? Expression.Block(callExpr, Expression.Constant(null, typeof(object)))
            : Expression.Convert(callExpr, typeof(object));

        return Expression.Lambda<Func<object?[], object?>>(body, argsParam).Compile();
    }

    private static Type ResolveClrType(string clrType) => (clrType ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "bool" => typeof(bool),
        "byte" => typeof(byte),
        "ushort" => typeof(ushort),
        "int" => typeof(int),
        "uint" => typeof(uint),
        "long" => typeof(long),
        "float" => typeof(float),
        "double" => typeof(double),
        "string" => typeof(string),
        "json" => typeof(string),
        "vec3" => typeof(Vector3),
        "vec3?" => typeof(Vector3?),
        "vec3[]" => typeof(List<Vector3>),
        _ => throw new IpcInvocationException("IPC_TYPE_ERROR", $"Unsupported IPC wire type '{clrType}'.")
    };
}
