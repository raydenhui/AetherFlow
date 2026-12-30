using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class PluginSettingsBridgeTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-settings-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(0, 38412)]
    [InlineData(80, 1024)]
    [InlineData(1024, 1024)]
    [InlineData(41234, 41234)]
    [InlineData(65535, 65535)]
    [InlineData(99999, 65535)]
    public void Normalize_ClampsPortToSafeUnprivilegedRange(int rawPort, int expectedPort)
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { WebServerPort = rawPort });
        Assert.Equal(expectedPort, snap.WebServerPort);
    }

    [Theory]
    [InlineData("light", "light")]
    [InlineData("LIGHT", "light")]
    [InlineData("dark", "dark")]
    [InlineData("invalid", "dark")]
    [InlineData("", "dark")]
    public void Normalize_EnforcesValidThemeValues(string rawTheme, string expected)
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { Theme = rawTheme });
        Assert.Equal(expected, snap.Theme);
    }

    [Theory]
    [InlineData("auto", "auto")]
    [InlineData("en", "en")]
    [InlineData("zh-TW", "zh-TW")]
    [InlineData("zh_Hant", "zh-TW")]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh_Hans", "zh-CN")]
    [InlineData("ja", "ja")]
    [InlineData("ja-JP", "ja")]
    [InlineData("invalid", "auto")]
    public void Normalize_EnforcesValidLanguageSettings(string rawLanguage, string expected)
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { Language = rawLanguage });
        Assert.Equal(expected, snap.Language);
    }

    [Theory]
    [InlineData("bezier", "bezier")]
    [InlineData("STEP", "step")]
    [InlineData("straight", "straight")]
    [InlineData("wavy", "bezier")]
    public void Normalize_EnforcesValidEdgeRoutingStyles(string rawStyle, string expected)
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { DefaultEdgeStyle = rawStyle });
        Assert.Equal(expected, snap.DefaultEdgeStyle);
    }

    [Theory]
    [InlineData("zoom", "zoom")]
    [InlineData("AUTO", "auto")]
    [InlineData(" pan ", "pan")]
    [InlineData("invalid", "zoom")]
    [InlineData("", "zoom")]
    public void Normalize_EnforcesValidCanvasWheelModes(string rawMode, string expected)
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { CanvasWheelMode = rawMode });
        Assert.Equal(expected, snap.CanvasWheelMode);
    }

    [Theory]
    [InlineData("debug", "DEBUG")]
    [InlineData("WARN", "WARN")]
    [InlineData("info", "INFO")]
    [InlineData("TRACE", "INFO")]
    public void Normalize_EnforcesValidLogLevels(string rawLevel, string expected)
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { LogLevel = rawLevel });
        Assert.Equal(expected, snap.LogLevel);
    }

    [Fact]
    public void Normalize_ClampsTimeoutAndRetries()
    {
        var low = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { DefaultNodeTimeoutMs = -500, DefaultMaxRetries = -2 });
        Assert.Equal(0, low.DefaultNodeTimeoutMs);
        Assert.Equal(0, low.DefaultMaxRetries);

        var high = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { DefaultNodeTimeoutMs = 999_999, DefaultMaxRetries = 50 });
        Assert.Equal(300_000, high.DefaultNodeTimeoutMs);
        Assert.Equal(20, high.DefaultMaxRetries);
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 5)]
    [InlineData(4, 5)]
    [InlineData(5, 5)]
    [InlineData(30, 30)]
    [InlineData(100, 100)]
    [InlineData(250, 100)]
    public void Normalize_ClampsStuckWatchdogThresholdToZeroOrRange5To100(int raw, int expected)
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { StuckWatchdogThreshold = raw });
        Assert.Equal(expected, snap.StuckWatchdogThreshold);
    }

    [Theory]
    [InlineData(-50, 200)]
    [InlineData(0, 200)]
    [InlineData(1, 10)]
    [InlineData(9, 10)]
    [InlineData(10, 10)]
    [InlineData(200, 200)]
    [InlineData(1000, 1000)]
    [InlineData(5000, 1000)]
    public void Normalize_ClampsMaxExecutionHistoryRecordsWithNonPositiveDefault(int raw, int expected)
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { MaxExecutionHistoryRecords = raw });
        Assert.Equal(expected, snap.MaxExecutionHistoryRecords);
    }

    [Theory]
    [InlineData(-10, 500)]
    [InlineData(0, 500)]
    [InlineData(1, 50)]
    [InlineData(49, 50)]
    [InlineData(50, 50)]
    [InlineData(500, 500)]
    [InlineData(2000, 2000)]
    [InlineData(9999, 2000)]
    public void Normalize_ClampsMaxLogsPerRunRecordWithNonPositiveDefault(int raw, int expected)
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot { MaxLogsPerRunRecord = raw });
        Assert.Equal(expected, snap.MaxLogsPerRunRecord);
    }

    [Fact]
    public void Normalize_HandlesNullStringsAndNullWatchedItemIdsCleanly()
    {
        var snap = PluginSettingsSnapshot.Normalize(new PluginSettingsSnapshot
        {
            Theme = null!,
            Language = null!,
            DefaultEdgeStyle = null!,
            CanvasWheelMode = null!,
            LogLevel = null!,
            EmergencyStopHotkey = null!,
            SessionLogPath = null!,
            WatchedItemIds = null!
        });

        Assert.Equal("dark", snap.Theme);
        Assert.Equal("auto", snap.Language);
        Assert.Equal("bezier", snap.DefaultEdgeStyle);
        Assert.Equal("zoom", snap.CanvasWheelMode);
        Assert.Equal("INFO", snap.LogLevel);
        Assert.Equal("Ctrl+Shift+Backspace", snap.EmergencyStopHotkey);
        Assert.Equal(string.Empty, snap.SessionLogPath);
        Assert.Empty(snap.WatchedItemIds);
    }

    [Fact]
    public void PluginSettingsUpdate_ApplyTo_UpdatesAll29PersistedFieldsAndPreservesReadOnlyMetadata()
    {
        var current = PluginSettingsSnapshot.Default with
        {
            EmergencyStopHotkey = "Ctrl+Shift+Backspace",
            SessionLogPath = "/tmp/session.log"
        };

        var update = new PluginSettingsUpdate
        {
            WebServerPort = 41234,
            AutoStartWebServer = false,
            AbortOnLogout = false,
            PauseOnDeath = false,
            PauseOnZoneChange = false,
            PauseOnCutscene = false,
            PauseOnDutyPop = false,
            PauseOnTell = true,
            PauseOnGmChat = false,
            StuckWatchdogThreshold = 25,
            ShowMiniHudWhenRunning = true,
            DefaultNodeTimeoutMs = 15_000,
            DefaultMaxRetries = 3,
            Theme = "light",
            Language = "ja",
            DefaultEdgeStyle = "straight",
            FloatLoopEdgesAboveNodes = false,
            ShowEdgeArrows = false,
            SnapToGrid = true,
            AutoFitOnOpen = false,
            ShowMinimap = false,
            CanvasWheelMode = "pan",
            LogLevel = "DEBUG",
            WatchedItemIds = [36116u, 1036116u, 42u],
            PersistExecutionHistory = false,
            MaxExecutionHistoryRecords = 350,
            MaxLogsPerRunRecord = 750,
            TriggersArmed = true,
            DisarmTriggersOnEmergencyStop = false
        };

        var next = update.ApplyTo(current);

        Assert.Equal(41234, next.WebServerPort);
        Assert.False(next.AutoStartWebServer);
        Assert.False(next.AbortOnLogout);
        Assert.False(next.PauseOnDeath);
        Assert.False(next.PauseOnZoneChange);
        Assert.False(next.PauseOnCutscene);
        Assert.False(next.PauseOnDutyPop);
        Assert.True(next.PauseOnTell);
        Assert.False(next.PauseOnGmChat);
        Assert.Equal(25, next.StuckWatchdogThreshold);
        Assert.True(next.ShowMiniHudWhenRunning);
        Assert.Equal(15_000, next.DefaultNodeTimeoutMs);
        Assert.Equal(3, next.DefaultMaxRetries);
        Assert.Equal("light", next.Theme);
        Assert.Equal("ja", next.Language);
        Assert.Equal("straight", next.DefaultEdgeStyle);
        Assert.False(next.FloatLoopEdgesAboveNodes);
        Assert.False(next.ShowEdgeArrows);
        Assert.True(next.SnapToGrid);
        Assert.False(next.AutoFitOnOpen);
        Assert.False(next.ShowMinimap);
        Assert.Equal("pan", next.CanvasWheelMode);
        Assert.Equal("DEBUG", next.LogLevel);
        Assert.Equal(new uint[] { 36116u, 42u }, next.WatchedItemIds);
        Assert.False(next.PersistExecutionHistory);
        Assert.Equal(350, next.MaxExecutionHistoryRecords);
        Assert.Equal(750, next.MaxLogsPerRunRecord);
        Assert.True(next.TriggersArmed);
        Assert.False(next.DisarmTriggersOnEmergencyStop);
        Assert.Equal("Ctrl+Shift+Backspace", next.EmergencyStopHotkey);
        Assert.Equal("/tmp/session.log", next.SessionLogPath);
    }

    [Fact]
    public void InMemorySettingsStore_UpdateAndResetEmitEventsAndIsolateFaultingSubscribers()
    {
        var store = new InMemoryPluginSettingsStore(new PluginSettingsSnapshot { SessionLogPath = "/tmp/a.log" });
        var received = new List<PluginSettingsSnapshot>();

        store.SettingsChanged += _ => throw new InvalidOperationException("Boom subscriber");
        store.SettingsChanged += s => received.Add(s);

        var updated = store.UpdateSettings(new PluginSettingsUpdate
        {
            WebServerPort = 40000,
            Theme = "light",
            DefaultEdgeStyle = "step",
            SnapToGrid = true,
            ShowMinimap = false,
            CanvasWheelMode = "auto",
            AbortOnLogout = false,
            PauseOnCutscene = false,
            PauseOnDutyPop = false,
            PauseOnTell = true,
            PauseOnGmChat = false,
            StuckWatchdogThreshold = 15,
            ShowMiniHudWhenRunning = true
        });

        Assert.Equal(40000, updated.WebServerPort);
        Assert.Equal("light", updated.Theme);
        Assert.Equal("step", updated.DefaultEdgeStyle);
        Assert.True(updated.SnapToGrid);
        Assert.False(updated.ShowMinimap);
        Assert.Equal("auto", updated.CanvasWheelMode);
        Assert.False(updated.AbortOnLogout);
        Assert.False(updated.PauseOnCutscene);
        Assert.False(updated.PauseOnDutyPop);
        Assert.True(updated.PauseOnTell);
        Assert.False(updated.PauseOnGmChat);
        Assert.Equal(15, updated.StuckWatchdogThreshold);
        Assert.True(updated.ShowMiniHudWhenRunning);
        Assert.Equal("/tmp/a.log", updated.SessionLogPath);
        Assert.Single(received);

        var reset = store.ResetSettings();
        Assert.Equal(38412, reset.WebServerPort);
        Assert.Equal("dark", reset.Theme);
        Assert.Equal("bezier", reset.DefaultEdgeStyle);
        Assert.False(reset.SnapToGrid);
        Assert.True(reset.ShowMinimap);
        Assert.Equal("zoom", reset.CanvasWheelMode);
        Assert.True(reset.AbortOnLogout);
        Assert.True(reset.PauseOnCutscene);
        Assert.True(reset.PauseOnDutyPop);
        Assert.False(reset.PauseOnTell);
        Assert.True(reset.PauseOnGmChat);
        Assert.Equal(0, reset.StuckWatchdogThreshold);
        Assert.False(reset.ShowMiniHudWhenRunning);
        Assert.Equal("/tmp/a.log", reset.SessionLogPath);
        Assert.Equal(2, received.Count);
    }

    [Fact]
    public async Task LocalWebBridge_SettingsRpcSyncsAcrossMultipleConnectedWebSockets()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();
        var registry = new BuiltInNodeRegistry();
        var settingsStore = new InMemoryPluginSettingsStore();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null, settingsStore);
        bridge.Start(0);

        using var ws1 = await ConnectAsync(bridge);
        using var ws2 = await ConnectAsync(bridge);

        // Read initial settings via ws1
        using (var getDoc = await RpcAsync(ws1, "s1", "settings.get"))
        {
            Assert.True(getDoc.RootElement.GetProperty("ok").GetBoolean());
            var res = getDoc.RootElement.GetProperty("result");
            Assert.Equal("dark", res.GetProperty("theme").GetString());
            Assert.True(res.GetProperty("pauseOnCutscene").GetBoolean());
            Assert.True(res.GetProperty("pauseOnDutyPop").GetBoolean());
            Assert.False(res.GetProperty("pauseOnTell").GetBoolean());
            Assert.True(res.GetProperty("pauseOnGmChat").GetBoolean());
            Assert.Equal(0, res.GetProperty("stuckWatchdogThreshold").GetInt32());
            Assert.False(res.GetProperty("showMiniHudWhenRunning").GetBoolean());
        }

        // Update settings via ws1
        using (var updDoc = await RpcAsync(ws1, "s2", "settings.update", new
        {
            settings = new
            {
                theme = "light",
                defaultEdgeStyle = "step",
                pauseOnDeath = false,
                pauseOnCutscene = false,
                pauseOnDutyPop = false,
                pauseOnTell = true,
                pauseOnGmChat = false,
                stuckWatchdogThreshold = 12,
                showMiniHudWhenRunning = true,
                snapToGrid = true
            }
        }))
        {
            Assert.True(updDoc.RootElement.GetProperty("ok").GetBoolean());
            var res = updDoc.RootElement.GetProperty("result");
            Assert.Equal("light", res.GetProperty("theme").GetString());
            Assert.Equal("step", res.GetProperty("defaultEdgeStyle").GetString());
            Assert.False(res.GetProperty("pauseOnDeath").GetBoolean());
            Assert.False(res.GetProperty("pauseOnCutscene").GetBoolean());
            Assert.False(res.GetProperty("pauseOnDutyPop").GetBoolean());
            Assert.True(res.GetProperty("pauseOnTell").GetBoolean());
            Assert.False(res.GetProperty("pauseOnGmChat").GetBoolean());
            Assert.Equal(12, res.GetProperty("stuckWatchdogThreshold").GetInt32());
            Assert.True(res.GetProperty("showMiniHudWhenRunning").GetBoolean());
            Assert.True(res.GetProperty("snapToGrid").GetBoolean());
        }

        // ws2 receives live settings.changed push event
        var pushMsg = await ReceiveEventAsync(ws2, "settings.changed");
        using (var pushDoc = JsonDocument.Parse(pushMsg))
        {
            var payload = pushDoc.RootElement.GetProperty("payload");
            Assert.Equal("light", payload.GetProperty("theme").GetString());
            Assert.Equal("step", payload.GetProperty("defaultEdgeStyle").GetString());
            Assert.True(payload.GetProperty("pauseOnTell").GetBoolean());
            Assert.Equal(12, payload.GetProperty("stuckWatchdogThreshold").GetInt32());
            Assert.True(payload.GetProperty("showMiniHudWhenRunning").GetBoolean());
            Assert.True(payload.GetProperty("snapToGrid").GetBoolean());
        }

        // Reset via ws2 broadcasts default dark theme back
        using (var resetDoc = await RpcAsync(ws2, "s3", "settings.reset"))
        {
            Assert.True(resetDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("dark", resetDoc.RootElement.GetProperty("result").GetProperty("theme").GetString());
        }

        // Because Broadcast runs asynchronously off-thread, ws1 may still receive its own earlier
        // "light" settings.changed event after its s2 RPC reply before the "dark" reset event arrives.
        var resetPush = await ReceiveEventMatchingAsync(
            ws1,
            "settings.changed",
            static raw => raw.Contains("\"theme\": \"dark\"", StringComparison.Ordinal));
        Assert.Contains("\"theme\": \"dark\"", resetPush, StringComparison.Ordinal);
    }

    [Fact]
    public void CoalescedAsyncSaver_AllowsImmediateConcurrentReadsAndWritesDuringBlockingSave()
    {
        using var saveEntered = new ManualResetEventSlim(false);
        using var allowSaveFinish = new ManualResetEventSlim(false);
        var saveCount = 0;

        var store = new InMemoryPluginSettingsStore();
        using var saver = new CoalescedAsyncSaver(() =>
        {
            if (Interlocked.Increment(ref saveCount) == 1)
            {
                saveEntered.Set();
                allowSaveFinish.Wait(TimeSpan.FromSeconds(5));
            }
        });

        store.UpdateSettings(new PluginSettingsUpdate { Theme = "light" });
        saver.RequestSave();
        Assert.True(saveEntered.Wait(TimeSpan.FromSeconds(5)), "First save should have entered background callback.");

        // While save #1 is blocked on disk I/O, GetSettings() and RequestSave() must return immediately.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var snap = store.GetSettings();
        Assert.Equal("light", snap.Theme);
        store.UpdateSettings(new PluginSettingsUpdate { WebServerPort = 41000 });
        saver.RequestSave();
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(250), $"Expected non-blocking read/write during save, took {sw.ElapsedMilliseconds} ms.");

        allowSaveFinish.Set();
        saver.Dispose();

        // Both the initial save and the coalesced follow-up save must have run before Dispose returned.
        Assert.Equal(2, Volatile.Read(ref saveCount));
    }

    [Fact]
    public async Task CoalescedAsyncSaver_DisposeWaitsForInFlightSaveAndFlushesPendingSave()
    {
        using var saveEntered = new ManualResetEventSlim(false);
        using var allowSaveFinish = new ManualResetEventSlim(false);
        var completedSaves = 0;
        var inFlight = 0;
        var overlapped = false;

        var saver = new CoalescedAsyncSaver(() =>
        {
            if (Interlocked.Exchange(ref inFlight, 1) != 0)
                overlapped = true;

            try
            {
                var callNum = Volatile.Read(ref completedSaves) + 1;
                if (callNum == 1)
                {
                    saveEntered.Set();
                    allowSaveFinish.Wait(TimeSpan.FromSeconds(5));
                }
                Interlocked.Increment(ref completedSaves);
            }
            finally
            {
                Interlocked.Exchange(ref inFlight, 0);
            }
        });

        saver.RequestSave();
        Assert.True(saveEntered.Wait(TimeSpan.FromSeconds(5)));

        // Queue a second pending save while save #1 is still blocked inside _saveAction().
        saver.RequestSave();

        var disposeTask = Task.Factory.StartNew(
            saver.Dispose,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        // Dispose must still be waiting while save #1 is blocked.
        var winner = await Task.WhenAny(disposeTask, Task.Delay(80));
        Assert.NotSame(disposeTask, winner);

        allowSaveFinish.Set();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(overlapped, "Saves must never overlap.");
        Assert.Equal(2, Volatile.Read(ref completedSaves));

        // Requests after Dispose must be ignored and never invoke _saveAction again.
        saver.RequestSave();
        await Task.Delay(50);
        Assert.Equal(2, Volatile.Read(ref completedSaves));
    }

    [Fact]
    public void CoalescedAsyncSaver_CoalescesBurstSavesAndIsolatesSaveExceptions()
    {
        using var firstEntered = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        var calls = 0;

        using var saver = new CoalescedAsyncSaver(() =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
            {
                firstEntered.Set();
                releaseFirst.Wait(TimeSpan.FromSeconds(5));
                throw new IOException("Simulated transient disk failure");
            }
        });

        saver.RequestSave();
        Assert.True(firstEntered.Wait(TimeSpan.FromSeconds(5)));

        // Hammer 50 burst requests while save #1 is blocked and will throw.
        for (var i = 0; i < 50; i++)
            saver.RequestSave();

        releaseFirst.Set();
        saver.Dispose();

        // All 50 queued requests coalesce into 1 follow-up save, and save #1's exception is isolated.
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    private static async Task<ClientWebSocket> ConnectAsync(LocalWebBridge bridge)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);
        _ = await ReceiveTextAsync(ws);
        _ = await ReceiveTextAsync(ws);
        return ws;
    }

    private static async Task<JsonDocument> RpcAsync(ClientWebSocket ws, string id, string method, object? parameters = null)
    {
        var payload = WorkflowJson.Serialize(new { id, method, @params = parameters ?? new { } });
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveTextAsync(ws);
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("id", out var rid) && rid.GetString() == id)
                return doc;
            doc.Dispose();
        }
        throw new TimeoutException($"Timed out waiting for RPC {method}");
    }

    private static Task<string> ReceiveEventAsync(ClientWebSocket ws, string eventName)
        => ReceiveEventMatchingAsync(ws, eventName, static _ => true);

    private static async Task<string> ReceiveEventMatchingAsync(
        ClientWebSocket ws,
        string eventName,
        Func<string, bool> predicate)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!cts.IsCancellationRequested)
        {
            var raw = await ReceiveTextAsync(ws);
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("event", out var evt) &&
                evt.GetString() == eventName &&
                predicate(raw))
            {
                return raw;
            }
        }
        throw new TimeoutException($"Timed out waiting for event '{eventName}'");
    }

    private static async Task<string> ReceiveTextAsync(ClientWebSocket ws)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(buf, cts.Token);
            ms.Write(buf, 0, res.Count);
        } while (!res.EndOfMessage);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
