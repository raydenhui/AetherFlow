using System.Text.RegularExpressions;
using System.Threading.Channels;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Expressions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Storage;

namespace AetherFlow.Core.Runtime;

/// <summary>
/// Off-thread automatic workflow trigger evaluator supporting GameState (rising-edge + HoldMs debounce),
/// Interval, Chat (regex with 100 ms timeout), and Hotkey triggers.
/// All timing uses <see cref="TimeProvider"/> for deterministic offline tests with <c>ManualTimeProvider</c>.
/// </summary>
public sealed class WorkflowTriggerEngine : ITriggerEngine, IDisposable
{
    public const int TickIntervalMs = 200;
    public const int ChannelCapacity = 128;
    public const int MaxQueuedTriggers = 4;
    public static readonly TimeSpan PreemptTimeout = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan InvalidWorkflowWarnInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ChatRegexTimeout = TimeSpan.FromMilliseconds(100);

    private readonly WorkflowRunner _runner;
    private readonly WorkflowRepository _repository;
    private readonly INodeRegistry _registry;
    private readonly IGameGateway _game;
    private readonly WatchedSnapshotGameGateway _watchedGateway;
    private readonly ExpressionEvaluator _expressions;
    private readonly TimeProvider _time;
    private readonly IPluginSettingsStore? _settings;
    private readonly Action<string, string>? _onLog;

    private readonly Channel<ChatTriggerEvent> _chatChannel;
    private readonly Channel<HotkeyTriggerEvent> _hotkeyChannel;

    private const long KillSwitchMask = 1L;
    private const long GenerationStep = 2L;

    private readonly object _gate = new();
    private readonly object _settingsSyncGate = new();
    private readonly object _stateNotifyGate = new();
    private readonly Dictionary<string, TriggerRuntimeState> _runtimeStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastInvalidWarnAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastFiredByWorkflow = new(StringComparer.Ordinal);
    private readonly List<QueuedTriggerFire> _queue = [];

    private IReadOnlyList<IndexedWorkflowTriggers> _index = [];
    private ActiveHotkeyBinding[] _activeHotkeys = [];
    private TriggerStatusSnapshot _cachedStatus;

    private bool _armed;
    // Bit 0 = KillSwitchMask (1 when lock-free emergency disarm is active);
    // Bits 1..63 = monotonic generation incremented by GenerationStep (2) via lock-free CAS.
    private long _armState;
    private int _settingsSyncOwnerThreadId;
    [ThreadStatic]
    private static WorkflowTriggerEngine? _repoSaveSuppressEngine;
    private int _pendingSettingsSyncCount;
    private int _externalSettingsDirty;
    private string? _disarmReason;
    private bool _pendingDisarmLog;
    private bool _pendingDisarmStateEvent;
    private bool _hasActiveChatTriggers;
    private bool _wasLoggedIn;
    private bool _needsReseed;
    private int _disposed;
    private long _rebuildSeq;
    private long _appliedRebuildSeq;
    private int _repoRebuildPending;
    private int _repoRebuildRunning;

    private readonly CancellationTokenSource _loopCts = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly Task? _loopTask;

    public WorkflowTriggerEngine(
        WorkflowRunner runner,
        WorkflowRepository repository,
        INodeRegistry registry,
        IGameGateway game,
        ExpressionEvaluator? expressions = null,
        TimeProvider? time = null,
        IPluginSettingsStore? settings = null,
        Action<string, string>? onLog = null,
        bool autoStart = true)
    {
        _runner = runner;
        _repository = repository;
        _registry = registry;
        _game = game;
        _watchedGateway = new WatchedSnapshotGameGateway(game);
        _expressions = expressions ?? new ExpressionEvaluator();
        _time = time ?? TimeProvider.System;
        _settings = settings;
        _onLog = onLog;

        _chatChannel = Channel.CreateBounded<ChatTriggerEvent>(new BoundedChannelOptions(ChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        _hotkeyChannel = Channel.CreateBounded<HotkeyTriggerEvent>(new BoundedChannelOptions(ChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

        _armed = settings?.GetSettings().TriggersArmed ?? false;
        _needsReseed = true;
        _cachedStatus = new TriggerStatusSnapshot(_armed, null, 0, 0, 0, []);

        _repository.Changed += OnRepositoryChanged;
        if (_settings is not null)
            _settings.SettingsChanged += OnSettingsChanged;

        RebuildIndex();

        if (autoStart)
            _loopTask = Task.Run(() => RunLoopAsync(_loopCts.Token));
    }

    public event Action<TriggerStatusSnapshot>? StateChanged;
    public event Action<TriggerFiredEvent>? TriggerFired;

    // Read _armState before _armed so CompleteDisarm's write order (_armed = false, then CAS clear bit 0)
    // can never momentarily flash IsArmed == true.
    public bool IsArmed => !IsKillSwitchActive(Volatile.Read(ref _armState)) && Volatile.Read(ref _armed);

    public bool HasActiveChatTriggers => IsArmed && Volatile.Read(ref _hasActiveChatTriggers);

    public TriggerStatusSnapshot GetStatusSnapshot() => Volatile.Read(ref _cachedStatus);

    public ActiveHotkeyBinding[] GetActiveHotkeys() => IsArmed ? Volatile.Read(ref _activeHotkeys) : [];

    public void EnqueueChatEvent(ChatTriggerEvent evt)
    {
        if (Volatile.Read(ref _disposed) != 0 || !HasActiveChatTriggers)
            return;
        if (_chatChannel.Writer.TryWrite(evt))
            SignalWake();
    }

    public void EnqueueHotkeyEvent(HotkeyTriggerEvent evt)
    {
        if (Volatile.Read(ref _disposed) != 0 || !IsArmed)
            return;
        if (_hotkeyChannel.Writer.TryWrite(evt))
            SignalWake();
    }

    private void SignalWake()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        try
        {
            if (_wakeSignal.CurrentCount == 0)
                _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signaled; coalesce harmlessly.
        }
        catch (ObjectDisposedException)
        {
            // Engine is shutting down.
        }
    }

    public TriggerStatusSnapshot SetArmed(bool armed, string? reason = null)
        => SetArmedCore(armed, reason, expectedArmState: null, allowExternalReconcile: true);

    private TriggerStatusSnapshot SetArmedCore(bool armed, string? reason, long? expectedArmState, bool allowExternalReconcile)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetStatusSnapshot();

        TriggerStatusSnapshot status = default!;
        bool emitLog = false;
        bool emitState = false;
        string? effectiveReason = reason;
        long postArmState = 0;
        var incrementedSync = false;
        var committed = false;
        var syncResult = SettingsSyncResult.SupersededOrDisposed;
        var shouldReconcileExternal = false;

        try
        {
            lock (_gate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return GetStatusSnapshot();

                var currentArmState = Volatile.Read(ref _armState);
                if (expectedArmState is { } expected &&
                    (Volatile.Read(ref _pendingSettingsSyncCount) != 0 || currentArmState != expected))
                {
                    return GetStatusSnapshot();
                }

                var wasArmed = _armed;
                var wasKillSwitched = IsKillSwitchActive(currentArmState);
                var stateChanged = wasArmed != armed;
                var reasonChanged = !armed && !string.Equals(_disarmReason, reason, StringComparison.Ordinal);

                // True no-op: already in target state, no active kill-switch, and no disarm reason change.
                // Return early without advancing _armState or touching _pendingSettingsSyncCount so any
                // concurrent in-flight transition's postArmState remains valid and emits its log/event.
                if (!stateChanged && !wasKillSwitched && !reasonChanged)
                    return _cachedStatus;

                // Increment _pendingSettingsSyncCount BEFORE advancing _armState so concurrent
                // OnSettingsChanged cannot observe the new _armState before SyncArmedSettingToStore finishes.
                Interlocked.Increment(ref _pendingSettingsSyncCount);
                incrementedSync = true;

                if (expectedArmState is { } expectedState)
                {
                    // Commit the CAS BEFORE mutating _armed, _disarmReason, or _cachedStatus so a racing
                    // RequestDisarmImmediate() never observes a rolled-back IsArmed flash.
                    var nextState = expectedState + GenerationStep;
                    if (Interlocked.CompareExchange(ref _armState, nextState, expectedState) != expectedState)
                    {
                        status = _cachedStatus;
                    }
                    else
                    {
                        postArmState = nextState;
                        committed = true;
                    }
                }
                else
                {
                    committed = true;
                }

                if (committed)
                {
                    if (armed)
                    {
                        emitLog = true;
                        emitState = true;
                        _disarmReason = null;
                        _pendingDisarmLog = false;
                        _pendingDisarmStateEvent = false;
                        _needsReseed = true;
                        // Populate bindings before publishing _armed = true and clearing bit 0 so lock-free readers
                        // observe populated chat/hotkey caches the instant IsArmed becomes true.
                        status = RebuildActiveBindingsAndStatusLocked(effectivelyArmedOverride: true);
                        DrainPendingChannelsLocked();
                        Volatile.Write(ref _armed, true);
                        if (!expectedArmState.HasValue)
                            postArmState = AdvanceArmStateClearKillSwitchLocked();
                        SignalWake();
                    }
                    else
                    {
                        Volatile.Write(ref _armed, false);
                        if (!expectedArmState.HasValue)
                            postArmState = AdvanceArmStateClearKillSwitchLocked();

                        var shouldDisarm = wasArmed || reasonChanged;
                        _disarmReason = reason;
                        // Accumulate pending disarm notifications so if an Emergency Stop (RequestDisarmImmediate
                        // + CompleteDisarm) supersedes us before we emit, CompleteDisarm inherits and emits them.
                        _pendingDisarmLog |= shouldDisarm;
                        _pendingDisarmStateEvent |= shouldDisarm;
                        emitLog = _pendingDisarmLog;
                        emitState = _pendingDisarmStateEvent;
                        effectiveReason = _disarmReason ?? reason;

                        _queue.Clear();
                        DrainPendingChannelsLocked();
                        status = RebuildActiveBindingsAndStatusLocked(effectivelyArmedOverride: false);
                    }
                }
            }

            if (committed)
                syncResult = SyncArmedSettingToStore();
        }
        finally
        {
            if (incrementedSync && Interlocked.Decrement(ref _pendingSettingsSyncCount) == 0 && allowExternalReconcile)
            {
                var storeErrorUnsuperseded = committed &&
                    syncResult == SettingsSyncResult.StoreError &&
                    Volatile.Read(ref _armState) == postArmState;
                if (!storeErrorUnsuperseded)
                    shouldReconcileExternal = true;
            }
        }

        if (committed)
        {
            if (armed)
            {
                if (emitLog && Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _armState) == postArmState)
                {
                    Log("INFO", $"Workflow triggers ARMED ({status.ArmedWorkflowCount} workflow(s), {status.ActiveTriggerCount} trigger(s)).");
                }

                if (emitState && Volatile.Read(ref _disposed) == 0)
                {
                    lock (_stateNotifyGate)
                    {
                        if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _armState) == postArmState)
                            RaiseStateChanged(status);
                    }
                }
            }
            else
            {
                EmitPendingDisarmNotifications(postArmState, effectiveReason, status, emitLog, emitState);
            }
        }

        if (shouldReconcileExternal)
            ReconcileExternalSettingsIfPending();

        return status;
    }

    public void Disarm(string reason) => SetArmed(false, reason);

    public long RequestDisarmImmediate()
    {
        // Strictly lock-free, allocation-free, zero logs/JSON, and zero non-atomic writes to _activeHotkeys
        // or _hasActiveChatTriggers so it is safe on IFramework.Update and UI Draw.
        while (true)
        {
            var current = Volatile.Read(ref _armState);
            var next = ((current & ~KillSwitchMask) + GenerationStep) | KillSwitchMask;
            if (Interlocked.CompareExchange(ref _armState, next, current) == current)
                return next;
        }
    }

    public void CompleteDisarm(string reason, long disarmToken)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _armState) != disarmToken)
            return;

        var clearedToken = disarmToken & ~KillSwitchMask;

        // Persist TriggersArmed = false while bit 0 (KillSwitchMask) is still set so any concurrent
        // unrelated SettingsChanged callback sees the active kill-switch or the already-updated store.
        if (_settings is not null)
        {
            lock (_settingsSyncGate)
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _armState) != disarmToken)
                    return;

                bool storeArmed;
                try
                {
                    storeArmed = _settings.GetSettings().TriggersArmed;
                }
                catch
                {
                    storeArmed = false;
                }

                if (Volatile.Read(ref _armState) != disarmToken)
                {
                    SyncArmedSettingToStoreLocked();
                    return;
                }

                if (storeArmed)
                {
                    var prevOwner = _settingsSyncOwnerThreadId;
                    Volatile.Write(ref _settingsSyncOwnerThreadId, Environment.CurrentManagedThreadId);
                    try
                    {
                        _settings.UpdateSettings(new PluginSettingsUpdate { TriggersArmed = false });
                    }
                    catch
                    {
                        // Settings update best-effort; arming state stays authoritative.
                    }
                    finally
                    {
                        Volatile.Write(ref _settingsSyncOwnerThreadId, prevOwner);
                    }

                    // If a newer SetArmed(true) raced during UpdateSettings, reconcile the store
                    // to the newer authoritative engine state and abort without clobbering.
                    if (Volatile.Read(ref _armState) != disarmToken)
                    {
                        SyncArmedSettingToStoreLocked();
                        return;
                    }
                }
            }
        }

        TriggerStatusSnapshot status = default!;
        bool shouldNotifyLog = false;
        bool shouldNotifyState = false;
        string? effectiveReason = reason;
        var incrementedSync = false;
        var committed = false;
        var syncResult = SettingsSyncResult.SupersededOrDisposed;
        var shouldReconcileExternal = false;

        try
        {
            lock (_gate)
            {
                // Abort without clobbering if disposed or a newer manual arm/disarm or newer stop superseded this token.
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _armState) != disarmToken)
                    return;

                // Increment _pendingSettingsSyncCount BEFORE clearing bit 0 on _armState so concurrent
                // OnSettingsChanged cannot observe the cleared _armState before SyncArmedSettingToStore finishes.
                Interlocked.Increment(ref _pendingSettingsSyncCount);
                incrementedSync = true;

                var wasArmed = _armed;
                Volatile.Write(ref _armed, false);

                // Atomically clear bit 0 only if no newer RequestDisarmImmediate() arrived while holding _gate.
                if (Interlocked.CompareExchange(ref _armState, clearedToken, disarmToken) != disarmToken)
                {
                    // A newer RequestDisarmImmediate() is active (bit 0 remains set); restore _armed so
                    // the newer CompleteDisarm accurately sees whether triggers were armed.
                    Volatile.Write(ref _armed, wasArmed);
                }
                else
                {
                    committed = true;

                    if (wasArmed)
                    {
                        _disarmReason = reason;
                        _pendingDisarmLog = true;
                        _pendingDisarmStateEvent = true;
                    }

                    // Carry pending notification flags across overlapping Emergency Stops (or superseded SetArmed(false))
                    // so a newer stop emits the single DISARMED log + StateChanged(Armed=false) if the earlier disarm was superseded.
                    shouldNotifyLog = _pendingDisarmLog;
                    shouldNotifyState = _pendingDisarmStateEvent;
                    effectiveReason = _disarmReason ?? reason;

                    _queue.Clear();
                    DrainPendingChannelsLocked();
                    status = RebuildActiveBindingsAndStatusLocked(effectivelyArmedOverride: false);
                }
            }

            if (committed)
            {
                // Final authoritative reconciliation in case an external store write landed between steps.
                syncResult = SyncArmedSettingToStore();
            }
        }
        finally
        {
            if (incrementedSync && Interlocked.Decrement(ref _pendingSettingsSyncCount) == 0)
            {
                var storeErrorUnsuperseded = committed &&
                    syncResult == SettingsSyncResult.StoreError &&
                    Volatile.Read(ref _armState) == clearedToken;
                if (!storeErrorUnsuperseded)
                    shouldReconcileExternal = true;
            }
        }

        if (committed)
            EmitPendingDisarmNotifications(clearedToken, effectiveReason, status, shouldNotifyLog, shouldNotifyState);

        if (shouldReconcileExternal)
            ReconcileExternalSettingsIfPending();
    }

    private void EmitPendingDisarmNotifications(
        long expectedArmState,
        string? effectiveReason,
        TriggerStatusSnapshot status,
        bool shouldNotifyLog,
        bool shouldNotifyState)
    {
        if (shouldNotifyLog && Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _armState) == expectedArmState)
        {
            var claimedLog = false;
            lock (_gate)
            {
                if (_pendingDisarmLog && Volatile.Read(ref _armState) == expectedArmState)
                {
                    _pendingDisarmLog = false;
                    claimedLog = true;
                }
            }

            if (claimedLog)
                Log("INFO", $"Workflow triggers DISARMED{(string.IsNullOrWhiteSpace(effectiveReason) ? "." : $": {effectiveReason}")}");
        }

        if (shouldNotifyState && Volatile.Read(ref _disposed) == 0)
        {
            lock (_stateNotifyGate)
            {
                if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _armState) == expectedArmState)
                {
                    var claimedEvent = false;
                    lock (_gate)
                    {
                        if (_pendingDisarmStateEvent && Volatile.Read(ref _armState) == expectedArmState)
                        {
                            _pendingDisarmStateEvent = false;
                            claimedEvent = true;
                        }
                    }

                    if (claimedEvent)
                        RaiseStateChanged(status);
                }
            }
        }
    }

    private void ReconcileExternalSettingsIfPending()
    {
        if (_settings is null)
            return;

        for (var attempt = 0; attempt < 16; attempt++)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            if (Volatile.Read(ref _externalSettingsDirty) == 0)
                return;

            if (Volatile.Read(ref _pendingSettingsSyncCount) != 0)
                return;

            if (Interlocked.Exchange(ref _externalSettingsDirty, 0) == 0)
                return;

            var expectedArmState = Volatile.Read(ref _armState);
            if (IsKillSwitchActive(expectedArmState))
                return;

            if (Volatile.Read(ref _pendingSettingsSyncCount) != 0)
            {
                Interlocked.Exchange(ref _externalSettingsDirty, 1);
                if (Volatile.Read(ref _pendingSettingsSyncCount) != 0)
                    return;
                continue;
            }

            bool storeArmed;
            try
            {
                storeArmed = _settings.GetSettings().TriggersArmed;
            }
            catch
            {
                return;
            }

            if (Volatile.Read(ref _pendingSettingsSyncCount) != 0)
            {
                Interlocked.Exchange(ref _externalSettingsDirty, 1);
                if (Volatile.Read(ref _pendingSettingsSyncCount) != 0)
                    return;
                continue;
            }

            if (Volatile.Read(ref _armState) != expectedArmState)
                continue;

            if (IsArmed != storeArmed)
                SetArmedCore(storeArmed, reason: null, expectedArmState: expectedArmState, allowExternalReconcile: false);
        }
    }

    private static bool IsKillSwitchActive(long armState) => (armState & KillSwitchMask) != 0;

    private long AdvanceArmStateClearKillSwitchLocked()
    {
        while (true)
        {
            var current = Volatile.Read(ref _armState);
            var next = (current & ~KillSwitchMask) + GenerationStep;
            if (Interlocked.CompareExchange(ref _armState, next, current) == current)
                return next;
        }
    }

    private enum SettingsSyncResult
    {
        Synced,
        SupersededOrDisposed,
        StoreError
    }

    private SettingsSyncResult SyncArmedSettingToStore()
    {
        if (_settings is null)
            return SettingsSyncResult.Synced;

        if (Volatile.Read(ref _disposed) != 0)
            return SettingsSyncResult.SupersededOrDisposed;

        lock (_settingsSyncGate)
            return SyncArmedSettingToStoreLocked();
    }

    private SettingsSyncResult SyncArmedSettingToStoreLocked()
    {
        if (_settings is null)
            return SettingsSyncResult.Synced;

        if (Volatile.Read(ref _disposed) != 0)
            return SettingsSyncResult.SupersededOrDisposed;

        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return SettingsSyncResult.SupersededOrDisposed;

            var armState = Volatile.Read(ref _armState);
            if (IsKillSwitchActive(armState))
                return SettingsSyncResult.SupersededOrDisposed;

            var targetArmed = Volatile.Read(ref _armed);
            if (Volatile.Read(ref _armState) != armState)
                continue;

            bool currentSetting;
            try
            {
                currentSetting = _settings.GetSettings().TriggersArmed;
            }
            catch
            {
                return SettingsSyncResult.StoreError;
            }

            if (Volatile.Read(ref _armState) != armState)
                continue;

            if (currentSetting == targetArmed)
                return SettingsSyncResult.Synced;

            var prevOwner = _settingsSyncOwnerThreadId;
            Volatile.Write(ref _settingsSyncOwnerThreadId, Environment.CurrentManagedThreadId);
            try
            {
                _settings.UpdateSettings(new PluginSettingsUpdate { TriggersArmed = targetArmed });
            }
            catch
            {
                // Settings update best-effort; arming state stays authoritative.
                return SettingsSyncResult.StoreError;
            }
            finally
            {
                Volatile.Write(ref _settingsSyncOwnerThreadId, prevOwner);
            }

            if (Volatile.Read(ref _armState) == armState)
                return SettingsSyncResult.Synced;
        }

        return SettingsSyncResult.SupersededOrDisposed;
    }

    public TriggerStatusSnapshot SetWorkflowEnabled(string workflowId, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(workflowId) || !WorkflowGraph.IsValidId(workflowId))
            throw new ArgumentException($"Invalid workflow ID '{workflowId}'.", nameof(workflowId));

        var wf = _repository.Get(workflowId)
            ?? throw new InvalidOperationException($"Workflow '{workflowId}' not found.");

        if (wf.TriggersEnabled != enabled)
        {
            var updated = wf with { TriggersEnabled = enabled };
            var previousSuppressEngine = _repoSaveSuppressEngine;
            _repoSaveSuppressEngine = this;
            try
            {
                _repository.Save(updated);
            }
            finally
            {
                _repoSaveSuppressEngine = previousSuppressEngine;
            }
        }

        RebuildIndex();
        return GetStatusSnapshot();
    }

    public void RebuildIndex()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var gen = Interlocked.Increment(ref _rebuildSeq);
        var workflows = _repository.ListAll();
        var indexed = new List<IndexedWorkflowTriggers>(workflows.Count);

        foreach (var wf in workflows)
        {
            var compiled = new List<CompiledTrigger>();
            if (wf.Triggers is { Count: > 0 })
            {
                foreach (var trig in wf.Triggers)
                {
                    if (string.IsNullOrWhiteSpace(trig.Id))
                        continue;

                    Regex? chatRegex = null;
                    if (trig.Kind == WorkflowTriggerKind.Chat && !string.IsNullOrWhiteSpace(trig.ChatPattern))
                    {
                        try
                        {
                            chatRegex = new Regex(trig.ChatPattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, ChatRegexTimeout);
                        }
                        catch (ArgumentException)
                        {
                            // Invalid regex is caught by WorkflowValidator; skip compiling.
                        }
                    }

                    TriggerChord? hotkeyChord = null;
                    if (trig.Kind == WorkflowTriggerKind.Hotkey &&
                        TriggerHotkeyParser.TryParse(trig.Hotkey, out var parsedChord, out _, out _))
                    {
                        hotkeyChord = parsedChord;
                    }

                    var usesDispatch = !string.IsNullOrWhiteSpace(trig.Condition) && ExpressionEvaluator.UsesGatewayDispatch(trig.Condition);
                    var staticItemIds = new List<uint>();
                    if (usesDispatch && !string.IsNullOrWhiteSpace(trig.Condition))
                    {
                        ExpressionEvaluator.ExtractInventoryItemIds(trig.Condition, wf.Variables, id =>
                        {
                            if (id > 0)
                            {
                                var norm = id >= 1_000_000 ? id % 1_000_000 : id;
                                if (norm > 0 && norm <= uint.MaxValue)
                                    staticItemIds.Add((uint)norm);
                            }
                        });
                    }

                    compiled.Add(new CompiledTrigger(
                        WorkflowId: wf.Id,
                        WorkflowName: wf.Name,
                        Trigger: trig,
                        ChatRegex: chatRegex,
                        HotkeyChord: hotkeyChord,
                        UsesGatewayDispatch: usesDispatch,
                        StaticItemIds: staticItemIds));
                }
            }

            indexed.Add(new IndexedWorkflowTriggers(wf, compiled));
        }

        TriggerStatusSnapshot status;
        long armState;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0 || gen < _appliedRebuildSeq)
                return;

            _appliedRebuildSeq = gen;
            _index = indexed;
            PruneStaleStateLocked(indexed);
            status = RebuildActiveBindingsAndStatusLocked();
            armState = Volatile.Read(ref _armState);
        }

        SignalWake();

        if (Volatile.Read(ref _disposed) == 0)
        {
            lock (_stateNotifyGate)
            {
                if (Volatile.Read(ref _disposed) == 0 &&
                    Volatile.Read(ref _armState) == armState &&
                    Volatile.Read(ref _appliedRebuildSeq) == gen)
                {
                    RaiseStateChanged(status);
                }
            }
        }
    }

    /// <summary>
    /// Executes one deterministic evaluation tick (used by the background loop and deterministic unit tests).
    /// </summary>
    public async Task TickOnceAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        IReadOnlyList<IndexedWorkflowTriggers> snapshotIndex;
        bool armed;
        bool shouldReseed;
        lock (_gate)
        {
            armed = _armed && !IsKillSwitchActive(Volatile.Read(ref _armState));
            snapshotIndex = _index;
            shouldReseed = _needsReseed;
            if (armed)
                _needsReseed = false;
        }

        if (!armed)
        {
            DrainPendingChannels();
            return;
        }

        var now = _time.GetUtcNow();
        var gameSnap = _game.LatestSnapshot;

        // Global safety suppression while logged out, zoning, or dead.
        if (!gameSnap.IsLoggedIn)
        {
            lock (_gate)
            {
                _wasLoggedIn = false;
                _needsReseed = true;
            }
            DrainPendingChannels();
            return;
        }

        bool justLoggedIn;
        lock (_gate)
        {
            justLoggedIn = !_wasLoggedIn;
            _wasLoggedIn = true;
        }

        if (justLoggedIn)
            shouldReseed = true;

        if (gameSnap.IsBetweenAreas || gameSnap.IsDead)
        {
            // Keep edge state quiet during loading screens or KO; discard stale chat/hotkey bursts.
            DrainPendingChannels();
            return;
        }

        if (shouldReseed)
        {
            await SeedGameStateAndIntervalEdgesAsync(snapshotIndex, gameSnap, now, ct).ConfigureAwait(false);
        }

        if (!IsArmed)
        {
            DrainPendingChannels();
            return;
        }

        lock (_gate)
            snapshotIndex = _index;

        // 1. Drain queued triggers if runner is free.
        await TryLaunchQueuedTriggerAsync(now, ct).ConfigureAwait(false);

        // 2. Drain Chat events.
        while (IsArmed && _chatChannel.Reader.TryRead(out var chatEvt))
        {
            await EvaluateChatEventAsync(snapshotIndex, chatEvt, now, ct).ConfigureAwait(false);
        }

        // 3. Drain Hotkey events.
        while (IsArmed && _hotkeyChannel.Reader.TryRead(out var hkEvt))
        {
            await EvaluateHotkeyEventAsync(snapshotIndex, hkEvt, now, ct).ConfigureAwait(false);
        }

        if (shouldReseed)
            return;

        if (!IsArmed)
        {
            DrainPendingChannels();
            return;
        }

        // 4. Evaluate GameState and Interval triggers.
        foreach (var entry in snapshotIndex)
        {
            if (!IsArmed)
            {
                DrainPendingChannels();
                return;
            }

            if (!entry.Graph.TriggersEnabled)
                continue;

            foreach (var compiled in entry.Triggers)
            {
                if (!IsArmed)
                {
                    DrainPendingChannels();
                    return;
                }

                if (!compiled.Trigger.Enabled)
                    continue;

                if (compiled.Trigger.Kind == WorkflowTriggerKind.GameState)
                {
                    await EvaluateGameStateTriggerAsync(entry.Graph, compiled, gameSnap, now, ct).ConfigureAwait(false);
                }
                else if (compiled.Trigger.Kind == WorkflowTriggerKind.Interval)
                {
                    await EvaluateIntervalTriggerAsync(entry.Graph, compiled, gameSnap, now, ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task SeedGameStateAndIntervalEdgesAsync(
        IReadOnlyList<IndexedWorkflowTriggers> snapshotIndex,
        GameStateSnapshot gameSnap,
        DateTimeOffset now,
        CancellationToken ct)
    {
        foreach (var entry in snapshotIndex)
        {
            if (!entry.Graph.TriggersEnabled)
                continue;

            foreach (var compiled in entry.Triggers)
            {
                if (!compiled.Trigger.Enabled)
                    continue;

                var state = GetOrCreateState(compiled.StateKey);
                if (compiled.Trigger.Kind == WorkflowTriggerKind.GameState &&
                    !string.IsNullOrWhiteSpace(compiled.Trigger.Condition))
                {
                    var matched = await EvaluateConditionSafeAsync(entry.Graph, compiled.Trigger.Condition, ct).ConfigureAwait(false);
                    state.Seeded = true;
                    state.PrevMatched = matched;
                    state.HoldStartedAt = null;
                    state.LastPollAt = now;
                }
                else if (compiled.Trigger.Kind == WorkflowTriggerKind.Interval)
                {
                    state.Seeded = true;
                    state.LastIntervalAnchorAt ??= now;
                }
            }
        }
    }

    private async Task EvaluateGameStateTriggerAsync(
        WorkflowGraph wf,
        CompiledTrigger compiled,
        GameStateSnapshot gameSnap,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var trig = compiled.Trigger;
        if (string.IsNullOrWhiteSpace(trig.Condition))
            return;

        var state = GetOrCreateState(compiled.StateKey);

        // Enforce PollIntervalMs >= 1000ms whenever expression requires unwatched micro-dispatched IGameGateway calls.
        var minPoll = NeedsUnwatchedGatewayDispatch(compiled, gameSnap)
            ? WorkflowTrigger.MinGatewayDispatchPollIntervalMs
            : WorkflowTrigger.MinPollIntervalMs;
        var effectivePollMs = Math.Max(minPoll, trig.PollIntervalMs);

        if (state.LastPollAt is { } lastPoll && (now - lastPoll).TotalMilliseconds < effectivePollMs)
            return;
        state.LastPollAt = now;

        var currMatched = await EvaluateConditionSafeAsync(wf, trig.Condition, ct).ConfigureAwait(false);

        if (!state.Seeded)
        {
            state.Seeded = true;
            state.PrevMatched = currMatched;
            state.HoldStartedAt = null;
            return;
        }

        if (!currMatched)
        {
            state.PrevMatched = false;
            state.HoldStartedAt = null;
            return;
        }

        // Already fired on this rising edge; wait for condition to drop false before re-arming.
        if (state.PrevMatched)
            return;

        var holdMs = Math.Max(0, trig.HoldMs);
        if (holdMs > 0)
        {
            state.HoldStartedAt ??= now;
            if ((now - state.HoldStartedAt.Value).TotalMilliseconds < holdMs)
                return;
        }

        // Rising edge held long enough -> latch and attempt fire!
        state.PrevMatched = true;
        state.HoldStartedAt = null;

        if (!IsCooldownElapsed(state, trig.CooldownMs, now))
            return;

        var payload = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["condition"] = WorkflowValue.FromString(trig.Condition),
            ["territoryId"] = WorkflowValue.FromInt(gameSnap.TerritoryType)
        };
        await HandleTriggerFireAsync(wf, trig, state, now, payload, ct).ConfigureAwait(false);
    }

    private async Task EvaluateIntervalTriggerAsync(
        WorkflowGraph wf,
        CompiledTrigger compiled,
        GameStateSnapshot gameSnap,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var trig = compiled.Trigger;
        var state = GetOrCreateState(compiled.StateKey);
        state.LastIntervalAnchorAt ??= now;

        var intervalMs = Math.Max(WorkflowTrigger.MinIntervalMs, trig.IntervalMs);
        if ((now - state.LastIntervalAnchorAt.Value).TotalMilliseconds < intervalMs)
            return;

        if (trig.OnlyWhenIdle &&
            (gameSnap.IsOccupied || gameSnap.IsInCombat || gameSnap.IsBetweenAreas || gameSnap.IsDead))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(trig.Condition))
        {
            var guardOk = await EvaluateConditionSafeAsync(wf, trig.Condition, ct).ConfigureAwait(false);
            if (!guardOk)
                return;
        }

        if (!IsCooldownElapsed(state, trig.CooldownMs, now))
            return;

        state.LastIntervalAnchorAt = now;
        var payload = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["intervalMs"] = WorkflowValue.FromInt(intervalMs)
        };
        await HandleTriggerFireAsync(wf, trig, state, now, payload, ct).ConfigureAwait(false);
    }

    private async Task EvaluateChatEventAsync(
        IReadOnlyList<IndexedWorkflowTriggers> snapshotIndex,
        ChatTriggerEvent evt,
        DateTimeOffset now,
        CancellationToken ct)
    {
        foreach (var entry in snapshotIndex)
        {
            if (!entry.Graph.TriggersEnabled)
                continue;

            foreach (var compiled in entry.Triggers)
            {
                var trig = compiled.Trigger;
                if (!trig.Enabled || trig.Kind != WorkflowTriggerKind.Chat)
                    continue;

                if (trig.ChatTypes is { Count: > 0 } &&
                    !trig.ChatTypes.Any(t => string.Equals(t?.Trim(), evt.ChatType, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(trig.SenderFilter) &&
                    !evt.Sender.Contains(trig.SenderFilter.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (compiled.ChatRegex is null)
                    continue;

                bool matched;
                try
                {
                    matched = compiled.ChatRegex.IsMatch(evt.Message);
                }
                catch (RegexMatchTimeoutException)
                {
                    LogRateLimitedWarn($"regex:{compiled.StateKey}", $"Chat trigger '{trig.Id}' regex timed out after 100 ms; skipping message.", now);
                    continue;
                }

                if (!matched)
                    continue;

                var state = GetOrCreateState(compiled.StateKey);
                if (!IsCooldownElapsed(state, trig.CooldownMs, now))
                    continue;

                var payload = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["chatType"] = WorkflowValue.FromString(evt.ChatType),
                    ["sender"] = WorkflowValue.FromString(evt.Sender),
                    ["message"] = WorkflowValue.FromString(evt.Message)
                };
                await HandleTriggerFireAsync(entry.Graph, trig, state, now, payload, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task EvaluateHotkeyEventAsync(
        IReadOnlyList<IndexedWorkflowTriggers> snapshotIndex,
        HotkeyTriggerEvent evt,
        DateTimeOffset now,
        CancellationToken ct)
    {
        foreach (var entry in snapshotIndex)
        {
            if (!entry.Graph.TriggersEnabled ||
                !string.Equals(entry.Graph.Id, evt.WorkflowId, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var compiled in entry.Triggers)
            {
                var trig = compiled.Trigger;
                if (!trig.Enabled || trig.Kind != WorkflowTriggerKind.Hotkey)
                    continue;

                if (!string.Equals(trig.Id, evt.TriggerId, StringComparison.Ordinal))
                    continue;

                var state = GetOrCreateState(compiled.StateKey);
                if (!IsCooldownElapsed(state, trig.CooldownMs, now))
                    continue;

                var payload = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
                {
                    ["hotkey"] = WorkflowValue.FromString(evt.NormalizedChord)
                };
                await HandleTriggerFireAsync(entry.Graph, trig, state, now, payload, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleTriggerFireAsync(
        WorkflowGraph wf,
        WorkflowTrigger trig,
        TriggerRuntimeState state,
        DateTimeOffset now,
        IReadOnlyDictionary<string, WorkflowValue> payload,
        CancellationToken ct)
    {
        if (!IsArmed)
            return;

        var fireCtx = new TriggerFireContext(
            Source: trig.ToTriggerSource(),
            TriggerId: trig.Id,
            Kind: trig.Kind,
            FiredAtUtc: now,
            Payload: payload);

        var runStatus = _runner.LatestSnapshot.Status;
        var isRunning = runStatus is RunStatus.Running or RunStatus.Paused;

        if (isRunning)
        {
            switch (trig.ConflictPolicy)
            {
                case TriggerConflictPolicy.Skip:
                    RaiseTriggerFired(new TriggerFiredEvent(wf.Id, wf.Name, trig.Id, fireCtx.Source, trig.Kind, now, "skipped", "Runner busy"));
                    return;

                case TriggerConflictPolicy.QueueOne:
                    var enqueued = TryEnqueueTrigger(new QueuedTriggerFire(wf.Id, trig.Id, trig.Kind, fireCtx, trig.VariableOverrides));
                    if (enqueued)
                    {
                        state.LastFiredAt = now;
                        RaiseTriggerFired(new TriggerFiredEvent(wf.Id, wf.Name, trig.Id, fireCtx.Source, trig.Kind, now, "queued", "Queued behind active run"));
                        PublishStatusSnapshot();
                    }
                    else
                    {
                        RaiseTriggerFired(new TriggerFiredEvent(wf.Id, wf.Name, trig.Id, fireCtx.Source, trig.Kind, now, "skipped", "Already queued or queue full"));
                    }
                    return;

                case TriggerConflictPolicy.Preempt:
                    var activeTask = _runner.ActiveRunTask;
                    _runner.Stop($"Preempted by trigger '{trig.Id}' ({wf.Name})");
                    if (activeTask is not null && !activeTask.IsCompleted)
                    {
                        var timeoutTask = Task.Delay(PreemptTimeout, _time, ct);
                        var finished = await Task.WhenAny(activeTask, timeoutTask).ConfigureAwait(false);
                        if (!ReferenceEquals(finished, activeTask))
                        {
                            Log("WARN", $"Trigger '{trig.Id}' preempt timed out after {PreemptTimeout.TotalSeconds:0}s waiting for active workflow to stop; skipping.");
                            RaiseTriggerFired(new TriggerFiredEvent(wf.Id, wf.Name, trig.Id, fireCtx.Source, trig.Kind, now, "preempt_timeout", "Active run did not stop within 2s"));
                            return;
                        }
                    }
                    if (!IsArmed)
                        return;
                    break;
            }
        }

        await LaunchWorkflowFromTriggerAsync(wf, trig, state, fireCtx, trig.VariableOverrides, now).ConfigureAwait(false);
    }

    private async Task TryLaunchQueuedTriggerAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!IsArmed)
            return;

        var runStatus = _runner.LatestSnapshot.Status;
        if (runStatus is RunStatus.Running or RunStatus.Paused)
            return;

        QueuedTriggerFire? next = null;
        lock (_gate)
        {
            if (!_armed || IsKillSwitchActive(Volatile.Read(ref _armState)))
                return;

            if (_queue.Count > 0)
            {
                next = _queue[0];
                _queue.RemoveAt(0);
            }
        }

        if (next is null)
            return;

        PublishStatusSnapshot();

        if (!IsArmed)
            return;

        var latestWf = _repository.Get(next.WorkflowId);
        if (latestWf is null || !latestWf.TriggersEnabled)
            return;

        var latestTrig = latestWf.Triggers?.FirstOrDefault(t => string.Equals(t.Id, next.TriggerId, StringComparison.Ordinal) && t.Enabled);
        if (latestTrig is null)
            return;

        var state = GetOrCreateState($"{latestWf.Id}:{latestTrig.Id}");
        await LaunchWorkflowFromTriggerAsync(latestWf, latestTrig, state, next.Context, next.VariableOverrides, now).ConfigureAwait(false);
    }

    private Task LaunchWorkflowFromTriggerAsync(
        WorkflowGraph wf,
        WorkflowTrigger trig,
        TriggerRuntimeState state,
        TriggerFireContext fireCtx,
        IReadOnlyDictionary<string, WorkflowValue>? overrides,
        DateTimeOffset now)
    {
        if (!IsArmed)
            return Task.CompletedTask;

        var errors = WorkflowValidator.ValidateForRun(wf, _registry, _repository)
            .Where(static i => i.Severity == ValidationSeverity.Error)
            .ToList();

        if (errors.Count > 0)
        {
            LogRateLimitedWarn(
                $"invalid:{wf.Id}",
                $"Skipping armed workflow '{wf.Name}' ({wf.Id}) triggered by '{trig.Id}': {errors[0].Message}",
                now);
            RaiseTriggerFired(new TriggerFiredEvent(wf.Id, wf.Name, trig.Id, fireCtx.Source, trig.Kind, now, "invalid", errors[0].Message));
            return Task.CompletedTask;
        }

        if (!IsArmed)
            return Task.CompletedTask;

        try
        {
            _ = _runner.StartAsync(
                wf,
                new RunStartOptions(
                    StartPaused: false,
                    TriggerSource: fireCtx.Source,
                    TriggerId: fireCtx.TriggerId,
                    TriggerContext: fireCtx),
                variableOverrides: overrides);

            state.LastFiredAt = now;
            lock (_gate)
                _lastFiredByWorkflow[wf.Id] = now;

            PublishStatusSnapshot();
            RaiseTriggerFired(new TriggerFiredEvent(wf.Id, wf.Name, trig.Id, fireCtx.Source, trig.Kind, now, "started"));
        }
        catch (Exception ex)
        {
            LogRateLimitedWarn($"launch:{wf.Id}", $"Failed to launch workflow '{wf.Id}' from trigger '{trig.Id}': {ex.Message}", now);
            RaiseTriggerFired(new TriggerFiredEvent(wf.Id, wf.Name, trig.Id, fireCtx.Source, trig.Kind, now, "error", ex.Message));
        }

        return Task.CompletedTask;
    }

    private bool TryEnqueueTrigger(QueuedTriggerFire item)
    {
        lock (_gate)
        {
            if (!_armed || IsKillSwitchActive(Volatile.Read(ref _armState)))
                return false;

            if (_queue.Count >= MaxQueuedTriggers)
                return false;

            if (_queue.Any(q => string.Equals(q.WorkflowId, item.WorkflowId, StringComparison.Ordinal) &&
                                string.Equals(q.TriggerId, item.TriggerId, StringComparison.Ordinal)))
            {
                return false;
            }

            _queue.Add(item);
            return true;
        }
    }

    private async ValueTask<bool> EvaluateConditionSafeAsync(WorkflowGraph wf, string condition, CancellationToken ct)
    {
        try
        {
            var vars = new Dictionary<string, WorkflowValue>(StringComparer.Ordinal);
            foreach (var (k, v) in wf.Variables)
                vars[k] = v.Default;

            var ctx = new ExpressionContext(
                vars,
                new Dictionary<string, IReadOnlyDictionary<string, WorkflowValue>>(StringComparer.Ordinal),
                _watchedGateway,
                Time: _time);

            var result = await _expressions.EvaluateAsync(condition, ctx, ct).ConfigureAwait(false);
            return result.AsBool();
        }
        catch (Exception ex)
        {
            LogRateLimitedWarn($"expr:{wf.Id}:{condition}", $"Trigger condition '{condition}' failed: {ex.Message}", _time.GetUtcNow());
            return false;
        }
    }

    private static bool NeedsUnwatchedGatewayDispatch(CompiledTrigger compiled, GameStateSnapshot snap)
    {
        if (!compiled.UsesGatewayDispatch)
            return false;

        if (compiled.StaticItemIds.Count == 0)
            return true;

        var watched = snap.WatchedItems;
        if (watched is null || watched.Count == 0)
            return true;

        foreach (var itemId in compiled.StaticItemIds)
        {
            var found = false;
            for (var i = 0; i < watched.Count; i++)
            {
                if (watched[i].ItemId == itemId)
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                return true;
        }

        return false;
    }

    private static bool IsCooldownElapsed(TriggerRuntimeState state, int cooldownMs, DateTimeOffset now)
    {
        var effectiveCooldown = Math.Max(WorkflowTrigger.MinCooldownMs, cooldownMs);
        return state.LastFiredAt is null || (now - state.LastFiredAt.Value).TotalMilliseconds >= effectiveCooldown;
    }

    private TriggerRuntimeState GetOrCreateState(string key)
    {
        lock (_gate)
        {
            if (!_runtimeStates.TryGetValue(key, out var st))
            {
                st = new TriggerRuntimeState();
                _runtimeStates[key] = st;
            }
            return st;
        }
    }

    private void LogRateLimitedWarn(string bucketKey, string message, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_lastInvalidWarnAt.TryGetValue(bucketKey, out var last) &&
                (now - last) < InvalidWorkflowWarnInterval)
            {
                return;
            }
            _lastInvalidWarnAt[bucketKey] = now;
        }

        Log("WARN", message);
    }

    private void PublishStatusSnapshot()
    {
        TriggerStatusSnapshot status;
        long armState;
        lock (_gate)
        {
            status = RebuildActiveBindingsAndStatusLocked();
            armState = Volatile.Read(ref _armState);
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            lock (_stateNotifyGate)
            {
                if (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _armState) == armState)
                    RaiseStateChanged(status);
            }
        }
    }

    private TriggerStatusSnapshot RebuildActiveBindingsAndStatusLocked(bool? effectivelyArmedOverride = null)
    {
        var effectivelyArmed = effectivelyArmedOverride ?? (_armed && !IsKillSwitchActive(Volatile.Read(ref _armState)));
        var hotkeys = new List<ActiveHotkeyBinding>();
        var wfStatuses = new List<TriggerWorkflowStatus>(_index.Count);
        var armedWfCount = 0;
        var activeTrigCount = 0;
        var anyChat = false;

        foreach (var entry in _index)
        {
            var enabledCount = 0;
            foreach (var c in entry.Triggers)
            {
                if (!c.Trigger.Enabled) continue;
                enabledCount++;

                if (effectivelyArmed && entry.Graph.TriggersEnabled)
                {
                    activeTrigCount++;
                    if (c.Trigger.Kind == WorkflowTriggerKind.Chat)
                        anyChat = true;
                    else if (c.Trigger.Kind == WorkflowTriggerKind.Hotkey && c.HotkeyChord is { } chord)
                        hotkeys.Add(new ActiveHotkeyBinding(chord, entry.Graph.Id, c.Trigger.Id));
                }
            }

            if (effectivelyArmed && entry.Graph.TriggersEnabled && enabledCount > 0)
                armedWfCount++;

            _lastFiredByWorkflow.TryGetValue(entry.Graph.Id, out var lastFired);
            if (entry.Triggers.Count > 0 || entry.Graph.TriggersEnabled)
            {
                wfStatuses.Add(new TriggerWorkflowStatus(
                    WorkflowId: entry.Graph.Id,
                    WorkflowName: entry.Graph.Name,
                    TriggersEnabled: entry.Graph.TriggersEnabled,
                    TotalTriggers: entry.Triggers.Count,
                    EnabledTriggers: enabledCount,
                    LastFiredAtUtc: lastFired == default ? null : lastFired));
            }
        }

        Volatile.Write(ref _hasActiveChatTriggers, effectivelyArmed && anyChat);
        Volatile.Write(ref _activeHotkeys, effectivelyArmed ? hotkeys.ToArray() : []);

        var snap = new TriggerStatusSnapshot(
            Armed: effectivelyArmed,
            DisarmReason: _disarmReason,
            ArmedWorkflowCount: armedWfCount,
            ActiveTriggerCount: activeTrigCount,
            QueuedCount: _queue.Count,
            Workflows: wfStatuses);
        Volatile.Write(ref _cachedStatus, snap);
        return snap;
    }

    private void DrainPendingChannels()
    {
        while (_chatChannel.Reader.TryRead(out _)) { }
        while (_hotkeyChannel.Reader.TryRead(out _)) { }
    }

    private void DrainPendingChannelsLocked() => DrainPendingChannels();

    private void OnRepositoryChanged(WorkflowRepositoryChangedEventArgs args)
    {
        if (Volatile.Read(ref _disposed) != 0 || ReferenceEquals(_repoSaveSuppressEngine, this))
            return;

        Interlocked.Exchange(ref _repoRebuildPending, 1);
        if (Interlocked.CompareExchange(ref _repoRebuildRunning, 1, 0) == 0)
            _ = Task.Run(DrainRepositoryRebuilds);
    }

    private void DrainRepositoryRebuilds()
    {
        while (true)
        {
            while (Volatile.Read(ref _disposed) == 0 && Interlocked.Exchange(ref _repoRebuildPending, 0) != 0)
            {
                try { RebuildIndex(); }
                catch { }
            }

            Volatile.Write(ref _repoRebuildRunning, 0);
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _repoRebuildPending) == 0)
                return;

            if (Interlocked.CompareExchange(ref _repoRebuildRunning, 1, 0) != 0)
                return;
        }
    }

    private void OnSettingsChanged(PluginSettingsSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        // Ignore synchronous self-echoes emitted while SyncArmedSettingToStore is persisting TriggersArmed.
        // If a re-entrant sibling SettingsChanged subscriber mutates TriggersArmed away from _armed on the
        // sync thread while no kill-switch is active, mark dirty so post-sync reconciliation converges it.
        if (Volatile.Read(ref _settingsSyncOwnerThreadId) == Environment.CurrentManagedThreadId)
        {
            if (!IsKillSwitchActive(Volatile.Read(ref _armState)) &&
                snapshot.TriggersArmed != Volatile.Read(ref _armed))
            {
                Interlocked.Exchange(ref _externalSettingsDirty, 1);
            }

            return;
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            // Capture _armState BEFORE checking _pendingSettingsSyncCount and reading the store:
            // SetArmedCore/CompleteDisarm increment _pendingSettingsSyncCount before advancing _armState
            // and decrement it only after SyncArmedSettingToStore finishes, so a reader observing a new
            // _armState must either see _pendingSettingsSyncCount > 0 (and defer via Dekker handshake)
            // or read the already-synced store.
            var expectedArmState = Volatile.Read(ref _armState);
            if (IsKillSwitchActive(expectedArmState))
                return;

            if (Volatile.Read(ref _pendingSettingsSyncCount) != 0)
            {
                // Dekker handshake: publish dirty (full barrier), then re-check _pendingSettingsSyncCount.
                // If still non-zero, the last decrementer to 0 is guaranteed to observe _externalSettingsDirty == 1.
                Interlocked.Exchange(ref _externalSettingsDirty, 1);
                if (Volatile.Read(ref _pendingSettingsSyncCount) != 0)
                    return;
                continue;
            }

            // Read the authoritative store value rather than the potentially stale event argument
            // (an earlier SettingsChanged subscriber may have spanned an Emergency Stop + CompleteDisarm).
            var currentArmed = _settings?.GetSettings().TriggersArmed ?? snapshot.TriggersArmed;

            if (Volatile.Read(ref _pendingSettingsSyncCount) != 0)
            {
                Interlocked.Exchange(ref _externalSettingsDirty, 1);
                if (Volatile.Read(ref _pendingSettingsSyncCount) != 0)
                    return;
                continue;
            }

            if (Volatile.Read(ref _armState) != expectedArmState)
                return;

            if (IsArmed != currentArmed)
                SetArmedCore(currentArmed, reason: null, expectedArmState: expectedArmState, allowExternalReconcile: true);

            return;
        }

        ReconcileExternalSettingsIfPending();
    }

    private void PruneStaleStateLocked(IReadOnlyList<IndexedWorkflowTriggers> indexed)
    {
        var liveWorkflowIds = new HashSet<string>(StringComparer.Ordinal);
        var liveStateKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in indexed)
        {
            liveWorkflowIds.Add(entry.Graph.Id);
            foreach (var c in entry.Triggers)
                liveStateKeys.Add(c.StateKey);
        }

        PruneDictionary(_runtimeStates, key => !liveStateKeys.Contains(key));
        PruneDictionary(_lastFiredByWorkflow, key => !liveWorkflowIds.Contains(key));
        PruneDictionary(_lastInvalidWarnAt, key =>
        {
            if (key.StartsWith("regex:", StringComparison.Ordinal))
                return !liveStateKeys.Contains(key[6..]);
            if (key.StartsWith("invalid:", StringComparison.Ordinal))
                return !liveWorkflowIds.Contains(key[8..]);
            if (key.StartsWith("launch:", StringComparison.Ordinal))
                return !liveWorkflowIds.Contains(key[7..]);
            if (key.StartsWith("expr:", StringComparison.Ordinal))
            {
                var rest = key[5..];
                var sep = rest.IndexOf(':');
                var wfId = sep >= 0 ? rest[..sep] : rest;
                return !liveWorkflowIds.Contains(wfId);
            }
            return false;
        });
    }

    private static void PruneDictionary<TValue>(Dictionary<string, TValue> dict, Func<string, bool> shouldRemove)
    {
        if (dict.Count == 0)
            return;

        List<string>? toRemove = null;
        foreach (var key in dict.Keys)
        {
            if (shouldRemove(key))
            {
                toRemove ??= [];
                toRemove.Add(key);
            }
        }

        if (toRemove is not null)
        {
            foreach (var key in toRemove)
                dict.Remove(key);
        }
    }

    internal (int RuntimeStates, int LastFiredByWorkflow, int LastInvalidWarnAt) GetInternalStateCountsForTests()
    {
        lock (_gate)
            return (_runtimeStates.Count, _lastFiredByWorkflow.Count, _lastInvalidWarnAt.Count);
    }

    private int ComputeLoopDelayMs()
    {
        IReadOnlyList<IndexedWorkflowTriggers> snapshotIndex;
        bool armed;
        lock (_gate)
        {
            snapshotIndex = _index;
            armed = _armed && !IsKillSwitchActive(Volatile.Read(ref _armState));
        }

        if (!armed)
            return TickIntervalMs;

        var snap = _game.LatestSnapshot;
        var minPoll = TickIntervalMs;
        foreach (var entry in snapshotIndex)
        {
            if (!entry.Graph.TriggersEnabled)
                continue;

            foreach (var compiled in entry.Triggers)
            {
                if (!compiled.Trigger.Enabled)
                    continue;

                if (compiled.Trigger.Kind == WorkflowTriggerKind.GameState)
                {
                    var minAllowed = NeedsUnwatchedGatewayDispatch(compiled, snap)
                        ? WorkflowTrigger.MinGatewayDispatchPollIntervalMs
                        : WorkflowTrigger.MinPollIntervalMs;
                    var poll = Math.Max(minAllowed, compiled.Trigger.PollIntervalMs);
                    if (poll < minPoll)
                        minPoll = poll;
                }
            }
        }

        return Math.Clamp(minPoll, WorkflowTrigger.MinPollIntervalMs, TickIntervalMs);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            while (_wakeSignal.Wait(0, CancellationToken.None)) { }

            try
            {
                await TickOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                LogRateLimitedWarn("loop-error", $"Trigger engine tick error: {ex.Message}", _time.GetUtcNow());
            }

            if (ct.IsCancellationRequested)
                break;

            if (_wakeSignal.Wait(0, CancellationToken.None))
                continue;

            var delayMs = ComputeLoopDelayMs();
            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var delayTask = Task.Delay(TimeSpan.FromMilliseconds(delayMs), _time, delayCts.Token);
            var wakeTask = _wakeSignal.WaitAsync(delayCts.Token);
            try
            {
                _ = await Task.WhenAny(delayTask, wakeTask).ConfigureAwait(false);
            }
            finally
            {
                delayCts.Cancel();
            }

            try { await delayTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
            try { await wakeTask.ConfigureAwait(false); } catch (OperationCanceledException) { }

            if (ct.IsCancellationRequested)
                break;
        }
    }

    private void Log(string level, string message)
    {
        try { _onLog?.Invoke(level, message); } catch { }
    }

    private void RaiseStateChanged(TriggerStatusSnapshot snapshot)
    {
        var handlers = StateChanged;
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action<TriggerStatusSnapshot>)d)(snapshot); }
            catch { }
        }
    }

    private void RaiseTriggerFired(TriggerFiredEvent evt)
    {
        var handlers = TriggerFired;
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action<TriggerFiredEvent>)d)(evt); }
            catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _repository.Changed -= OnRepositoryChanged;
        if (_settings is not null)
            _settings.SettingsChanged -= OnSettingsChanged;

        Volatile.Write(ref _armed, false);
        Volatile.Write(ref _hasActiveChatTriggers, false);
        Volatile.Write(ref _activeHotkeys, []);

        _loopCts.Cancel();
        _chatChannel.Writer.TryComplete();
        _hotkeyChannel.Writer.TryComplete();

        var loopStopped = true;
        try
        {
            if (_loopTask is not null)
                loopStopped = _loopTask.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Never throw out of plugin unload.
        }

        if (loopStopped)
            _wakeSignal.Dispose();
        _loopCts.Dispose();
    }

    private sealed class TriggerRuntimeState
    {
        public bool Seeded { get; set; }
        public bool PrevMatched { get; set; }
        public DateTimeOffset? HoldStartedAt { get; set; }
        public DateTimeOffset? LastPollAt { get; set; }
        public DateTimeOffset? LastFiredAt { get; set; }
        public DateTimeOffset? LastIntervalAnchorAt { get; set; }
    }

    private sealed record CompiledTrigger(
        string WorkflowId,
        string WorkflowName,
        WorkflowTrigger Trigger,
        Regex? ChatRegex,
        TriggerChord? HotkeyChord,
        bool UsesGatewayDispatch,
        IReadOnlyList<uint> StaticItemIds)
    {
        public string StateKey => $"{WorkflowId}:{Trigger.Id}";
    }

    private sealed record IndexedWorkflowTriggers(
        WorkflowGraph Graph,
        IReadOnlyList<CompiledTrigger> Triggers);

    private sealed record QueuedTriggerFire(
        string WorkflowId,
        string TriggerId,
        WorkflowTriggerKind Kind,
        TriggerFireContext Context,
        IReadOnlyDictionary<string, WorkflowValue>? VariableOverrides);

    /// <summary>
    /// Zero-dispatch gateway adapter for GameState trigger evaluation: serves watched items directly
    /// from <see cref="GameStateSnapshot.WatchedItems"/> without queuing a main-thread micro-op.
    /// </summary>
    private sealed class WatchedSnapshotGameGateway(IGameGateway inner) : IGameGateway
    {
        public GameStateSnapshot LatestSnapshot => inner.LatestSnapshot;

        public Task<int> GetItemCountAsync(uint itemId, bool hqOnly, CancellationToken ct)
        {
            var baseId = itemId >= 1_000_000 ? itemId % 1_000_000 : itemId;
            var watched = inner.LatestSnapshot.WatchedItems;
            if (watched is not null)
            {
                for (var i = 0; i < watched.Count; i++)
                {
                    if (watched[i].ItemId == baseId)
                        return Task.FromResult(hqOnly ? watched[i].HqCount : watched[i].TotalCount);
                }
            }

            return inner.GetItemCountAsync(itemId, hqOnly, ct);
        }

        public Task<bool> TryInteractNpcAsync(uint dataId, float maxDistance, CancellationToken ct)
            => inner.TryInteractNpcAsync(dataId, maxDistance, ct);
        public Task<bool> IsAddonReadyAsync(string addonName, CancellationToken ct)
            => inner.IsAddonReadyAsync(addonName, ct);
        public Task<bool> AdvanceTalkAsync(bool skipIfAlreadyClosed, CancellationToken ct)
            => inner.AdvanceTalkAsync(skipIfAlreadyClosed, ct);
        public Task<MenuSelectResult> SelectMenuAsync(string addonName, string? textPattern, int? fallbackIndex, CancellationToken ct)
            => inner.SelectMenuAsync(addonName, textPattern, fallbackIndex, ct);
        public Task<bool> SelectYesNoAsync(bool accept, string? promptContains, bool skipIfAlreadyClosed, CancellationToken ct)
            => inner.SelectYesNoAsync(accept, promptContains, skipIfAlreadyClosed, ct);
        public Task<bool> LeveActionAsync(string mode, uint leveId, string? titleContains, CancellationToken ct)
            => inner.LeveActionAsync(mode, leveId, titleContains, ct);
        public Task<bool> JournalActionAsync(string action, CancellationToken ct)
            => inner.JournalActionAsync(action, ct);
        public Task<bool> HandOverItemAsync(uint itemId, bool hqOnly, int quantity, CancellationToken ct)
            => inner.HandOverItemAsync(itemId, hqOnly, quantity, ct);
        public Task<int> CloseAddonsAsync(IReadOnlyList<string> addonNames, CancellationToken ct)
            => inner.CloseAddonsAsync(addonNames, ct);
        public Task<CapturedNpcInfo?> CaptureTargetNpcAsync(CancellationToken ct)
            => inner.CaptureTargetNpcAsync(ct);
        public Task<IReadOnlyList<string>> CaptureOpenAddonsAsync(CancellationToken ct)
            => inner.CaptureOpenAddonsAsync(ct);
        public Task<CapturedMenuInfo?> CaptureOpenMenuAsync(CancellationToken ct)
            => inner.CaptureOpenMenuAsync(ct);
        public Task<IReadOnlyList<CapturedLeveEntry>> CaptureOpenLevesAsync(CancellationToken ct)
            => inner.CaptureOpenLevesAsync(ct);
        public Task<IReadOnlyList<CapturedInventoryItem>> CaptureInventoryItemsAsync(CancellationToken ct)
            => inner.CaptureInventoryItemsAsync(ct);
        public void SetWatchedItemIds(IReadOnlyCollection<uint> pinnedIds, IReadOnlyCollection<uint> autoDiscoveredIds)
            => inner.SetWatchedItemIds(pinnedIds, autoDiscoveredIds);
        public Task<IReadOnlyList<ItemSearchEntry>> SearchItemsAsync(string query, int limit, CancellationToken ct)
            => inner.SearchItemsAsync(query, limit, ct);
    }
}
