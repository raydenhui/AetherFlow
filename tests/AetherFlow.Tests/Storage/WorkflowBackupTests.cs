using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;
using Xunit;

namespace AetherFlow.Tests.Storage;

public sealed class WorkflowBackupTests : IDisposable
{
    private readonly string _tempDir;

    public WorkflowBackupTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"af-backups-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }

    private static WorkflowGraph MakeWorkflow(string id, string name, int extraNodes = 0)
    {
        var nodes = new List<WorkflowNode>
        {
            new() { Id = "n_start", Type = "core.start", Label = "Start", Position = new(40, 120) }
        };
        var edges = new List<WorkflowEdge>();
        var prevId = "n_start";
        for (var i = 1; i <= extraNodes; i++)
        {
            var nodeId = $"n_log_{i}";
            nodes.Add(new WorkflowNode
            {
                Id = nodeId,
                Type = "core.log",
                Label = $"Step {i}",
                Position = new(40 + i * 320, 120),
                Config = new(StringComparer.Ordinal) { ["message"] = WorkflowValue.FromString($"v{extraNodes}-step{i}") }
            });
            edges.Add(new WorkflowEdge
            {
                Id = $"e_{i}",
                FromNode = prevId,
                FromPort = "exec.out",
                ToNode = nodeId,
                ToPort = "exec.in"
            });
            prevId = nodeId;
        }

        return new WorkflowGraph
        {
            Id = id,
            Name = name,
            Nodes = nodes,
            Edges = edges
        };
    }

    [Fact]
    public void Save_RetainsAtMostFiveRollingBackups_AndExcludesBackupsFromListAll()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 4, 24, 10, 0, 0, TimeSpan.Zero));
        var repo = new WorkflowRepository(_tempDir, clock);

        // Save 8 versions (initial write creates no backup; subsequent 7 overwrites create 7 backups -> capped at 5)
        for (var v = 1; v <= 8; v++)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            repo.Save(MakeWorkflow("wf-roll", $"Version {v}", extraNodes: v));
        }

        var list = repo.ListWithDiagnostics();
        Assert.Single(list.Workflows);
        Assert.Empty(list.Errors);
        Assert.Equal("Version 8", list.Workflows[0].Name);

        var backups = repo.ListBackups("wf-roll");
        Assert.Equal(WorkflowRepository.MaxBackupsPerWorkflow, backups.Count);
        // Newest backup is Version 7 (nodeCount = 1 + 7 = 8), oldest retained is Version 3 (nodeCount = 4)
        Assert.Equal(8, backups[0].NodeCount);
        Assert.Equal(7, backups[0].EdgeCount);
        Assert.Equal(4, backups[^1].NodeCount);
        Assert.True(backups[0].TimestampUtc > backups[^1].TimestampUtc);
        Assert.All(backups, b =>
        {
            Assert.Equal("wf-roll", b.WorkflowId);
            Assert.True(b.SizeBytes > 0);
            Assert.True(WorkflowRepository.IsValidBackupId(b.BackupId));
        });
    }

    [Fact]
    public void RestoreBackup_RestoresPreviousVersion_BacksUpOverwrittenLiveVersion_AndRaisesChanged()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 4, 24, 11, 0, 0, TimeSpan.Zero));
        var repo = new WorkflowRepository(_tempDir, clock);

        repo.Save(MakeWorkflow("wf-restore", "Initial", extraNodes: 1));
        clock.Advance(TimeSpan.FromSeconds(10));
        repo.Save(MakeWorkflow("wf-restore", "Edited", extraNodes: 3));

        var backupsBefore = repo.ListBackups("wf-restore");
        Assert.Single(backupsBefore);
        Assert.Equal(2, backupsBefore[0].NodeCount); // Initial had start + 1 node

        WorkflowRepositoryChangedEventArgs? changedEvent = null;
        repo.Changed += e => changedEvent = e;

        clock.Advance(TimeSpan.FromSeconds(10));
        var restored = repo.RestoreBackup("wf-restore", backupsBefore[0].BackupId);

        Assert.Equal("Initial", restored.Name);
        Assert.Equal(2, restored.Nodes.Count);
        Assert.Equal("Initial", repo.Get("wf-restore")!.Name);
        Assert.NotNull(changedEvent);
        Assert.Equal(WorkflowRepositoryChangeKind.Saved, changedEvent!.Kind);
        Assert.Equal("wf-restore", changedEvent.WorkflowId);

        // Overwritten "Edited" live file was backed up before restore so the restore itself is undoable
        var backupsAfter = repo.ListBackups("wf-restore");
        Assert.Equal(2, backupsAfter.Count);
        Assert.Equal(4, backupsAfter[0].NodeCount); // Edited had start + 3 nodes
    }

    [Fact]
    public void SaveAndRename_AndDelete_PreservePriorBackupSnapshot()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 4, 24, 12, 0, 0, TimeSpan.Zero));
        var repo = new WorkflowRepository(_tempDir, clock);

        repo.Save(MakeWorkflow("wf-old", "Before Rename", extraNodes: 1));
        clock.Advance(TimeSpan.FromSeconds(1));
        repo.SaveAndRename("wf-old", MakeWorkflow("wf-new", "After Rename", extraNodes: 2));

        var oldBackups = repo.ListBackups("wf-old");
        Assert.Single(oldBackups);
        Assert.Equal(2, oldBackups[0].NodeCount);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(repo.Delete("wf-new"));
        var deletedBackups = repo.ListBackups("wf-new");
        Assert.Single(deletedBackups);
        Assert.Equal(3, deletedBackups[0].NodeCount);
    }

    [Fact]
    public void Save_SameMillisecondTieBreaking_AvoidsCollisionsAndOrdersNewestFirst()
    {
        // Fixed timestamp (no clock advance) forces same-millisecond saves
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 4, 24, 13, 30, 45, 123, TimeSpan.Zero));
        var repo = new WorkflowRepository(_tempDir, clock);

        repo.Save(MakeWorkflow("wf-fast", "V1", extraNodes: 1));
        repo.Save(MakeWorkflow("wf-fast", "V2", extraNodes: 2));
        repo.Save(MakeWorkflow("wf-fast", "V3", extraNodes: 3));
        repo.Save(MakeWorkflow("wf-fast", "V4", extraNodes: 4));

        var backups = repo.ListBackups("wf-fast");
        Assert.Equal(3, backups.Count);
        Assert.Equal("20260424-133045123-2", backups[0].BackupId);
        Assert.Equal("20260424-133045123-1", backups[1].BackupId);
        Assert.Equal("20260424-133045123", backups[2].BackupId);
        // Newest backup holds V3 (4 nodes); oldest holds V1 (2 nodes)
        Assert.Equal(4, backups[0].NodeCount);
        Assert.Equal(3, backups[1].NodeCount);
        Assert.Equal(2, backups[2].NodeCount);
    }

    [Theory]
    [InlineData("../escape", "20260424-120000000")]
    [InlineData("wf-safe", "../20260424-120000000")]
    [InlineData("wf-safe", "..\\other")]
    [InlineData("wf-safe", "20260424-120000000.json")]
    [InlineData("wf-safe", "not-a-timestamp")]
    public void BackupApis_RejectPathTraversalAndInvalidIds(string workflowId, string backupId)
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(MakeWorkflow("wf-safe", "Safe"));

        if (!WorkflowGraph.IsValidId(workflowId))
            Assert.Throws<ArgumentException>(() => repo.ListBackups(workflowId));

        Assert.Throws<ArgumentException>(() => repo.RestoreBackup(workflowId, backupId));
    }

    [Fact]
    public void Save_FailsOpenWhenBackupDirectoryIsBlocked_AndLogsWarningOnce()
    {
        // Place a regular file at <dir>/.backups so creating .backups/<id> throws IOException
        File.WriteAllText(Path.Combine(_tempDir, ".backups"), "blocker");

        var warnings = new List<string>();
        var repo = new WorkflowRepository(_tempDir, onWarning: warnings.Add);

        repo.Save(MakeWorkflow("wf-failopen", "V1", extraNodes: 1));
        repo.Save(MakeWorkflow("wf-failopen", "V2", extraNodes: 2));
        repo.Save(MakeWorkflow("wf-failopen", "V3", extraNodes: 3));

        Assert.Equal("V3", repo.Get("wf-failopen")!.Name);
        Assert.Single(warnings);
    }

    [Fact]
    public async Task LocalWebBridge_ListBackupsAndRestoreBackup_RoundTripOverWebSocket()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 4, 24, 15, 0, 0, TimeSpan.Zero));
        var repo = new WorkflowRepository(_tempDir, clock);
        var registry = new BuiltInNodeRegistry();
        var gw = new FakeGameGateway();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, static _ => null);

        repo.Save(MakeWorkflow("wf-rpc", "RPC V1", extraNodes: 1));
        clock.Advance(TimeSpan.FromSeconds(5));
        repo.Save(MakeWorkflow("wf-rpc", "RPC V2", extraNodes: 3));

        bridge.Start(0);

        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);

        var listResp = await SendRpcAsync(ws, "b1", "workflow.listBackups", new { id = "wf-rpc" });
        Assert.True(listResp.GetProperty("ok").GetBoolean());
        var backupsEl = listResp.GetProperty("result").GetProperty("backups");
        Assert.Equal(1, backupsEl.GetArrayLength());
        var backupId = backupsEl[0].GetProperty("backupId").GetString()!;
        Assert.Equal(2, backupsEl[0].GetProperty("nodeCount").GetInt32());

        clock.Advance(TimeSpan.FromSeconds(5));
        var restoreResp = await SendRpcAsync(ws, "b2", "workflow.restoreBackup", new { id = "wf-rpc", backupId });
        Assert.True(restoreResp.GetProperty("ok").GetBoolean());
        Assert.True(restoreResp.GetProperty("result").GetProperty("restored").GetBoolean());
        Assert.Equal("RPC V1", restoreResp.GetProperty("result").GetProperty("workflow").GetProperty("name").GetString());

        // Invalid backupId returns JSON-RPC error instead of crashing socket
        var badResp = await SendRpcAsync(ws, "b3", "workflow.restoreBackup", new { id = "wf-rpc", backupId = "../../evil" });
        Assert.False(badResp.GetProperty("ok").GetBoolean());
        Assert.False(string.IsNullOrWhiteSpace(badResp.GetProperty("error").GetString()));
    }

    private static async Task<JsonElement> SendRpcAsync(ClientWebSocket ws, string id, string method, object parameters)
    {
        var payload = JsonSerializer.Serialize(new { id, method, @params = parameters }, WorkflowJson.Options);
        var bytes = Encoding.UTF8.GetBytes(payload);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);

        var buffer = new byte[16384];
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
                ms.Write(buffer, 0, res.Count);
            }
            while (!res.EndOfMessage);

            using var doc = JsonDocument.Parse(ms.ToArray());
            if (doc.RootElement.TryGetProperty("id", out var respId) &&
                respId.ValueKind == JsonValueKind.String &&
                string.Equals(respId.GetString(), id, StringComparison.Ordinal))
            {
                return doc.RootElement.Clone();
            }
        }
    }
}
