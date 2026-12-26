using System.Collections.Concurrent;
using AetherFlow.Core.Model;

namespace AetherFlow.Core.Extensions;

/// <summary>
/// Pure-Core, <see cref="TimeProvider"/>-driven scheduler for polling Tier 1 pack
/// <c>stateProviders</c>. Enforces the &gt;= 250 ms minimum poll interval, skips unloaded
/// plugins with zero IPC calls, batches all fields of a provider into one single
/// <see cref="IBatchIpcInvoker.InvokeBatchAsync"/> op, and applies a 3-error / 5 s
/// circuit breaker with single-warning log suppression.
/// </summary>
public sealed class PackStatePollScheduler
{
    public const int CircuitBreakerFailures = 3;
    public static readonly TimeSpan CircuitBreakerBackoff = TimeSpan.FromSeconds(5);

    private static readonly IReadOnlyDictionary<string, WorkflowValue> EmptyValues =
        new Dictionary<string, WorkflowValue>(0, StringComparer.OrdinalIgnoreCase);

    private sealed class ProviderPollState
    {
        public DateTimeOffset NextPollUtc;
        public int ConsecutiveErrors;
        public bool LoggedBreaker;
    }

    private readonly IExternalStateStore _stateStore;
    private readonly IIpcInvoker _ipc;
    private readonly TimeProvider _time;
    private readonly Action<string>? _onWarning;
    private readonly ConcurrentDictionary<string, ProviderPollState> _pollStates = new(StringComparer.OrdinalIgnoreCase);

    public PackStatePollScheduler(
        IExternalStateStore stateStore,
        IIpcInvoker ipc,
        TimeProvider? time = null,
        Action<string>? onWarning = null)
    {
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _ipc = ipc ?? throw new ArgumentNullException(nameof(ipc));
        _time = time ?? TimeProvider.System;
        _onWarning = onWarning;
    }

    public async Task TickAsync(IReadOnlyList<PackStatePollSpec> specs, CancellationToken ct)
    {
        if (specs is null || specs.Count == 0)
        {
            if (!_pollStates.IsEmpty)
                _pollStates.Clear();
            return;
        }

        // Prune poll state entries for removed namespaces so pack reloads never leak memory.
        if (_pollStates.Count > specs.Count)
        {
            var active = new HashSet<string>(specs.Count, StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < specs.Count; i++)
                active.Add(specs[i].NamespaceId);

            foreach (var key in _pollStates.Keys)
            {
                if (!active.Contains(key))
                    _pollStates.TryRemove(key, out _);
            }
        }

        var now = _time.GetUtcNow();
        for (var i = 0; i < specs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            await PollProviderIfDueAsync(specs[i], now, ct).ConfigureAwait(false);
        }
    }

    private async Task PollProviderIfDueAsync(PackStatePollSpec spec, DateTimeOffset now, CancellationToken ct)
    {
        var st = _pollStates.GetOrAdd(spec.NamespaceId, static _ => new ProviderPollState());
        if (now < st.NextPollUtc)
            return;

        var intervalMs = Math.Max(PackManifest.MinStatePollIntervalMs, spec.PollIntervalMs);
        st.NextPollUtc = now + TimeSpan.FromMilliseconds(intervalMs);

        if (!string.IsNullOrWhiteSpace(spec.RequiredPlugin) && !_ipc.IsPluginLoaded(spec.RequiredPlugin))
        {
            st.ConsecutiveErrors = 0;
            st.LoggedBreaker = false;
            _stateStore.UpdateValues(
                spec.NamespaceId,
                EmptyValues,
                "PluginMissing",
                $"Plugin '{spec.RequiredPlugin}' is not loaded.");
            return;
        }

        try
        {
            IReadOnlyDictionary<string, WorkflowValue> batchValues;
            var anyMainThread = false;
            var calls = new IpcBatchFieldCall[spec.Fields.Count];
            for (var i = 0; i < spec.Fields.Count; i++)
            {
                var field = spec.Fields[i];
                if (field.MainThread)
                    anyMainThread = true;
                calls[i] = new IpcBatchFieldCall(field.Key, field.Gate, field.ReturnType);
            }

            if (_ipc is IBatchIpcInvoker batchIpc)
            {
                batchValues = await batchIpc.InvokeBatchAsync(calls, anyMainThread, ct).ConfigureAwait(false);
            }
            else
            {
                var map = new Dictionary<string, WorkflowValue>(calls.Length, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < calls.Length; i++)
                {
                    var call = calls[i];
                    var field = spec.Fields[i];
                    map[call.Key] = await _ipc.InvokeAsync(call.GateName, [], call.ReturnType, field.MainThread, ct).ConfigureAwait(false);
                }
                batchValues = map;
            }

            st.ConsecutiveErrors = 0;
            st.LoggedBreaker = false;
            _stateStore.UpdateValues(spec.NamespaceId, batchValues, "Active", null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            st.ConsecutiveErrors++;
            if (st.ConsecutiveErrors >= CircuitBreakerFailures)
            {
                st.NextPollUtc = _time.GetUtcNow() + CircuitBreakerBackoff;
                _stateStore.UpdateValues(spec.NamespaceId, EmptyValues, "Faulted", ex.Message);
                if (!st.LoggedBreaker)
                {
                    st.LoggedBreaker = true;
                    _onWarning?.Invoke(
                        $"Extension state provider 'ext.{spec.NamespaceId}' tripped circuit breaker after {st.ConsecutiveErrors} errors (backing off 5s): {ex.Message}");
                }
            }
        }
    }
}
