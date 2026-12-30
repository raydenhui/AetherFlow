using System.IO.Compression;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Runtime;
using AetherFlow.Core.Storage;
using AetherFlow.Core.Web;

namespace AetherFlow.Tests;

public sealed class TemplatesAndSharingRpcTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-share-rpc-{Guid.NewGuid():N}");

    [Fact]
    public async Task TemplateAndShareCodeRpcs_ListInstantiateExportPreflightAndImportOverLoopbackWebSocket()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();
        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(0);

        using var ws = await ConnectAsync(bridge);

        // 1. template.list returns all 7 curated templates
        using (var listDoc = await RpcAsync(ws, "t1", "template.list"))
        {
            Assert.True(listDoc.RootElement.GetProperty("ok").GetBoolean());
            var arr = listDoc.RootElement.GetProperty("result");
            Assert.Equal(7, arr.GetArrayLength());
            Assert.Equal("leve-turnin", arr[0].GetProperty("id").GetString());
        }

        // 2. template.instantiate saves a new workflow and auto-suffixes on duplicate instantiation
        string firstId;
        using (var inst1 = await RpcAsync(ws, "t2", "template.instantiate", new { templateId = "leve-turnin" }))
        {
            Assert.True(inst1.RootElement.GetProperty("ok").GetBoolean());
            var result = inst1.RootElement.GetProperty("result");
            firstId = result.GetProperty("id").GetString()!;
            Assert.Equal("leve-turnin", firstId);
            Assert.NotNull(repo.Get(firstId));
        }

        using (var inst2 = await RpcAsync(ws, "t3", "template.instantiate", new { templateId = "leve-turnin" }))
        {
            Assert.True(inst2.RootElement.GetProperty("ok").GetBoolean());
            var secondId = inst2.RootElement.GetProperty("result").GetProperty("id").GetString()!;
            Assert.NotEqual(firstId, secondId);
            Assert.StartsWith("leve-turnin-", secondId, StringComparison.Ordinal);
        }

        // 3. workflow.exportShareCode returns compact AF1 code and byteLength
        string shareCode;
        using (var expDoc = await RpcAsync(ws, "s1", "workflow.exportShareCode", new { id = firstId }))
        {
            Assert.True(expDoc.RootElement.GetProperty("ok").GetBoolean());
            var result = expDoc.RootElement.GetProperty("result");
            shareCode = result.GetProperty("code").GetString()!;
            var byteLength = result.GetProperty("byteLength").GetInt32();
            Assert.StartsWith("AF1:", shareCode, StringComparison.Ordinal);
            Assert.Equal(Encoding.UTF8.GetByteCount(shareCode), byteLength);
        }

        // 4. workflow.preflightImport is strictly read-only, detects ID conflict, resolves item names, and reports zero missing built-in packs
        var filesBeforePreflight = Directory.GetFiles(_tempDir, "*.json").OrderBy(static x => x).ToArray();
        using (var pfDoc = await RpcAsync(ws, "p1", "workflow.preflightImport", new { input = shareCode }))
        {
            Assert.True(pfDoc.RootElement.GetProperty("ok").GetBoolean());
            var result = pfDoc.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("ok").GetBoolean());
            var pf = result.GetProperty("preflight");

            Assert.Equal("shareCode", pf.GetProperty("format").GetString());
            Assert.Equal("leve-turnin", pf.GetProperty("suggestedId").GetString());
            Assert.True(pf.GetProperty("idConflict").GetBoolean());
            Assert.True(pf.GetProperty("canRun").GetBoolean());
            Assert.Equal(0, pf.GetProperty("missingPacks").GetArrayLength());
            Assert.Equal(0, pf.GetProperty("ghostNodeTypes").GetArrayLength());
            Assert.Contains(
                pf.GetProperty("referencedNpcIds").EnumerateArray().Select(static e => e.GetUInt32()),
                id => id == 1037282u);
            Assert.Contains(
                pf.GetProperty("referencedItems").EnumerateArray(),
                el => el.GetProperty("itemId").GetUInt32() == 36116u &&
                      el.GetProperty("name").GetString() == "Tsai tou Vounou");
        }
        var filesAfterPreflight = Directory.GetFiles(_tempDir, "*.json").OrderBy(static x => x).ToArray();
        Assert.Equal(filesBeforePreflight, filesAfterPreflight);

        // 5. workflow.preflightImport rejects zip-bomb payload cleanly with { ok: false, error } and writes nothing
        var bombBytes = new byte[2 * 1024 * 1024];
        Array.Fill(bombBytes, (byte)'A');
        byte[] compressedBomb;
        using (var ms = new MemoryStream())
        {
            using (var deflate = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
                deflate.Write(bombBytes, 0, bombBytes.Length);
            compressedBomb = ms.ToArray();
        }
        var bombCode = "AF1:" + Convert.ToBase64String(compressedBomb).Replace('+', '-').Replace('/', '_').TrimEnd('=');

        using (var bombDoc = await RpcAsync(ws, "p2", "workflow.preflightImport", new { input = bombCode }))
        {
            Assert.True(bombDoc.RootElement.GetProperty("ok").GetBoolean());
            var result = bombDoc.RootElement.GetProperty("result");
            Assert.False(result.GetProperty("ok").GetBoolean());
            Assert.Contains("1024 KiB", result.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(filesBeforePreflight, Directory.GetFiles(_tempDir, "*.json").OrderBy(static x => x).ToArray());

        // 6. workflow.import accepts AF1 share code with custom targetId and conflict guard
        using (var conflictDoc = await RpcAsync(ws, "i1", "workflow.import", new { input = shareCode, targetId = firstId, overwrite = false }))
        {
            Assert.False(conflictDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Contains("already exists", conflictDoc.RootElement.GetProperty("error").GetString()!, StringComparison.OrdinalIgnoreCase);
        }

        using (var okImport = await RpcAsync(ws, "i2", "workflow.import", new { input = shareCode, targetId = "imported-from-af1", overwrite = false }))
        {
            Assert.True(okImport.RootElement.GetProperty("ok").GetBoolean());
            var result = okImport.RootElement.GetProperty("result");
            Assert.True(result.GetProperty("imported").GetBoolean());
            Assert.Equal("imported-from-af1", result.GetProperty("id").GetString());
            Assert.NotNull(repo.Get("imported-from-af1"));
        }

        // 7. Legacy { json, overwrite } import payload remains backward compatible
        var rawJson = repo.ExportJson("imported-from-af1");
        using (var legacyImport = await RpcAsync(ws, "i3", "workflow.import", new { json = rawJson, overwrite = false }))
        {
            Assert.True(legacyImport.RootElement.GetProperty("ok").GetBoolean());
            var newId = legacyImport.RootElement.GetProperty("result").GetProperty("id").GetString()!;
            Assert.NotEqual("imported-from-af1", newId);
            Assert.NotNull(repo.Get(newId));
        }
    }

    [Fact]
    public async Task BundleShareCodeRpcs_ExportPreflightAndImportWithResolutionsOverLoopbackWebSocket()
    {
        var gw = new FakeGameGateway();
        var repo = new WorkflowRepository(_tempDir);
        var registry = new BuiltInNodeRegistry();

        repo.Save(new WorkflowGraph
        {
            Id = "rpc-child",
            Name = "RPC Child",
            Nodes = [new WorkflowNode { Id = "s", Type = "core.start" }]
        });
        repo.Save(new WorkflowGraph
        {
            Id = "rpc-parent",
            Name = "RPC Parent",
            Nodes =
            [
                new WorkflowNode { Id = "s", Type = "core.start" },
                new WorkflowNode { Id = "c", Type = "core.subWorkflow", Config = new() { ["workflowId"] = WorkflowValue.FromString("rpc-child") } }
            ],
            Edges = [new WorkflowEdge { Id = "e1", FromNode = "s", FromPort = "exec.out", ToNode = "c", ToPort = "exec.in" }]
        });

        using var runner = new WorkflowRunner(registry, gw, workflowResolver: repo);
        using var bridge = new LocalWebBridge(runner, repo, registry, gw, _ => null);
        bridge.Start(0);
        using var ws = await ConnectAsync(bridge);

        string bundleCode;
        using (var exp = await RpcAsync(ws, "b1", "workflow.exportShareCode", new { id = "rpc-parent", includeSubWorkflows = true, sanitize = true }))
        {
            Assert.True(exp.RootElement.GetProperty("ok").GetBoolean());
            var res = exp.RootElement.GetProperty("result");
            bundleCode = res.GetProperty("code").GetString()!;
            Assert.StartsWith("AF1B:", bundleCode, StringComparison.Ordinal);
            Assert.True(res.GetProperty("isBundle").GetBoolean());
            Assert.Equal(2, res.GetProperty("workflowCount").GetInt32());
        }

        using (var pf = await RpcAsync(ws, "b2", "workflow.preflightImport", new { input = bundleCode }))
        {
            Assert.True(pf.RootElement.GetProperty("ok").GetBoolean());
            var res = pf.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("ok").GetBoolean());
            var preflight = res.GetProperty("preflight");
            Assert.True(preflight.GetProperty("isBundle").GetBoolean());
            Assert.Equal("bundle", preflight.GetProperty("format").GetString());
            Assert.Equal(2, preflight.GetProperty("bundleWorkflows").GetArrayLength());
            Assert.Equal(0, preflight.GetProperty("missingSubWorkflowIds").GetArrayLength());
        }

        using (var imp = await RpcAsync(ws, "b3", "workflow.import", new
        {
            input = bundleCode,
            resolutions = new[]
            {
                new { originalId = "rpc-parent", targetId = "rpc-parent-copy", overwrite = false, skip = false },
                new { originalId = "rpc-child", targetId = "rpc-child-copy", overwrite = false, skip = false }
            }
        }))
        {
            Assert.True(imp.RootElement.GetProperty("ok").GetBoolean());
            var res = imp.RootElement.GetProperty("result");
            Assert.True(res.GetProperty("isBundle").GetBoolean());
            Assert.Equal("rpc-parent-copy", res.GetProperty("id").GetString());
            Assert.Equal(2, res.GetProperty("importedIds").GetArrayLength());
        }

        Assert.Equal("rpc-child-copy", repo.Get("rpc-parent-copy")!.Nodes.Single(static n => n.Id == "c").Config["workflowId"].AsString());
        Assert.NotNull(repo.Get("rpc-child-copy"));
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
            // Ignore temp cleanup errors.
        }
    }

    private static async Task<ClientWebSocket> ConnectAsync(LocalWebBridge bridge)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", $"http://127.0.0.1:{bridge.BoundPort}");
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{bridge.BoundPort}/ws?token={bridge.SessionToken}"), CancellationToken.None);
        return ws;
    }

    private static async Task<JsonDocument> RpcAsync(ClientWebSocket ws, string id, string method, object? @params = null)
    {
        var payload = JsonSerializer.Serialize(new { id, method, @params }, WorkflowJson.Options);
        await ws.SendAsync(Encoding.UTF8.GetBytes(payload), WebSocketMessageType.Text, true, CancellationToken.None);

        var buffer = new byte[64 * 1024];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buffer, cts.Token);
                ms.Write(buffer, 0, res.Count);
            }
            while (!res.EndOfMessage);

            var doc = JsonDocument.Parse(ms.ToArray());
            if (doc.RootElement.TryGetProperty("id", out var respId) && respId.GetString() == id)
                return doc;

            doc.Dispose();
        }
    }
}
