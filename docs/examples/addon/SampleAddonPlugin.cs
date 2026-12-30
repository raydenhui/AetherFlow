using System.Collections.Concurrent;
using System.Text.Json;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;

namespace SampleAetherFlowAddon;

/// <summary>
/// Minimal standalone Dalamud plugin integrating with AetherFlow over Tier 3 JSON-over-IPC.
/// Requires zero binary reference to AetherFlow.dll.
/// </summary>
public sealed class SampleAddonPlugin : IDalamudPlugin
{
    private const string AddonId = "sample_companion";
    private const string IpcPrefix = "SampleAetherFlowAddon.AetherFlow";

    private readonly IDalamudPluginInterface _pi;
    private readonly ICallGateProvider<string, string, string> _startGate;
    private readonly ICallGateProvider<string, string> _pollGate;
    private readonly ICallGateProvider<string, object> _cancelGate;
    private readonly ICallGateProvider<string> _queryStateGate;
    private readonly ICallGateSubscriber<int, object> _onHostReady;
    private readonly ConcurrentDictionary<string, string> _activeJobs = new(StringComparer.Ordinal);
    private int _echoCount;

    public SampleAddonPlugin(IDalamudPluginInterface pluginInterface)
    {
        _pi = pluginInterface;

        _startGate = _pi.GetIpcProvider<string, string, string>($"{IpcPrefix}.Start");
        _pollGate = _pi.GetIpcProvider<string, string>($"{IpcPrefix}.Poll");
        _cancelGate = _pi.GetIpcProvider<string, object>($"{IpcPrefix}.Cancel");
        _queryStateGate = _pi.GetIpcProvider<string>($"{IpcPrefix}.QueryState");

        _startGate.RegisterFunc(HandleStart);
        _pollGate.RegisterFunc(HandlePoll);
        _cancelGate.RegisterAction(HandleCancel);
        _queryStateGate.RegisterFunc(HandleQueryState);

        _onHostReady = _pi.GetIpcSubscriber<int, object>("AetherFlow.OnHostReady");
        _onHostReady.Subscribe(OnHostReady);

        TryRegisterWithAetherFlow();
    }

    private void OnHostReady(int apiVersion)
    {
        if (apiVersion >= 1)
            TryRegisterWithAetherFlow();
    }

    private void TryRegisterWithAetherFlow()
    {
        try
        {
            var manifestPath = Path.Combine(Path.GetDirectoryName(_pi.AssemblyLocation.FullName)!, "manifest.json");
            var manifestJson = File.ReadAllText(manifestPath);
            var register = _pi.GetIpcSubscriber<string, string>("AetherFlow.RegisterAddon");
            _ = register.InvokeFunc(manifestJson);
            PushStateSnapshot();
        }
        catch
        {
            // AetherFlow is optional or not loaded yet; OnHostReady will retry registration.
        }
    }

    private string HandleStart(string execId, string requestJson)
    {
        using var doc = JsonDocument.Parse(requestJson);
        var root = doc.RootElement;
        var parameters = root.GetProperty("parameters");
        var message = parameters.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty : string.Empty;
        var mode = parameters.TryGetProperty("mode", out var md) ? md.GetString() ?? "plain" : "plain";

        var resultText = mode switch
        {
            "upper" => message.ToUpperInvariant(),
            "lower" => message.ToLowerInvariant(),
            _ => message
        };

        var count = Interlocked.Increment(ref _echoCount);
        _activeJobs[execId] = resultText;
        PushStateSnapshot();

        return JsonSerializer.Serialize(new
        {
            status = "completed",
            nextPort = "exec.out",
            outputs = new { text = resultText, length = resultText.Length, count }
        });
    }

    private string HandlePoll(string execId)
    {
        if (_activeJobs.TryRemove(execId, out var text))
        {
            return JsonSerializer.Serialize(new
            {
                status = "completed",
                nextPort = "exec.out",
                outputs = new { text, length = text.Length }
            });
        }

        return JsonSerializer.Serialize(new
        {
            status = "faulted",
            errorCode = "JOB_NOT_FOUND",
            errorMessage = $"Execution '{execId}' was not found."
        });
    }

    private void HandleCancel(string execId) => _activeJobs.TryRemove(execId, out _);

    private string HandleQueryState()
        => JsonSerializer.Serialize(new { ready = true, echoCount = Volatile.Read(ref _echoCount) });

    private void PushStateSnapshot()
    {
        try
        {
            var push = _pi.GetIpcSubscriber<string, string, bool>("AetherFlow.PushState");
            _ = push.InvokeFunc(AddonId, HandleQueryState());
        }
        catch
        {
            // Ignore when host is temporarily unavailable.
        }
    }

    public void Dispose()
    {
        _onHostReady.Unsubscribe(OnHostReady);
        try
        {
            var unregister = _pi.GetIpcSubscriber<string, bool>("AetherFlow.UnregisterAddon");
            _ = unregister.InvokeFunc(AddonId);
        }
        catch
        {
            // Host may already be unloaded.
        }

        _startGate.UnregisterFunc();
        _pollGate.UnregisterFunc();
        _cancelGate.UnregisterAction();
        _queryStateGate.UnregisterFunc();
    }
}
