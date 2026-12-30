using AetherFlow.Core.Model;
using AetherFlow.Core.Nodes;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowRepositoryExtendedTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-repo-ext-{Guid.NewGuid():N}");

    [Fact]
    public void Save_StampsUpdatedAtUtcAndRaisesChangedEvent()
    {
        var repo = new WorkflowRepository(_tempDir);
        WorkflowRepositoryChangedEventArgs? captured = null;
        repo.Changed += args => captured = args;

        var wf = WorkflowGraphEditor.CreateBlank("wf-stamp", "Stamp Test");
        repo.Save(wf);

        var loaded = repo.Get("wf-stamp");
        Assert.NotNull(loaded);
        Assert.NotNull(loaded!.UpdatedAtUtc);
        Assert.NotNull(captured);
        Assert.Equal(WorkflowRepositoryChangeKind.Saved, captured!.Kind);
        Assert.Equal("wf-stamp", captured.WorkflowId);
    }

    [Fact]
    public void Save_ReturnsStampedWorkflowMatchingPersistedDiskJson()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero));
        var repo = new WorkflowRepository(_tempDir, clock);

        var initial = WorkflowGraphEditor.CreateBlank("wf-stamped-return", "Stamped Return");
        var firstSaved = repo.Save(initial);
        Assert.Equal(clock.GetUtcNow(), firstSaved.UpdatedAtUtc);

        clock.Advance(TimeSpan.FromSeconds(5));
        var withPackNode = firstSaved with
        {
            Nodes =
            [
                .. firstSaved.Nodes,
                new WorkflowNode { Id = "n_pack", Type = "pack.vnavmesh.move" }
            ]
        };

        var persisted = repo.Save(withPackNode);
        var loaded = repo.Get("wf-stamped-return");

        Assert.NotNull(loaded);
        Assert.Equal(clock.GetUtcNow(), persisted.UpdatedAtUtc);
        Assert.Contains("core.builtin", persisted.RequiredPacks);
        Assert.Contains("pack.vnavmesh", persisted.RequiredPacks);
        Assert.Equal(WorkflowJson.Serialize(loaded), WorkflowJson.Serialize(persisted));
    }

    [Fact]
    public void Duplicate_ClonesWorkflowWithUniqueIdAndPreservesEdgeStyles()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();

        var copy1 = repo.Duplicate("starter-leve-turnin");
        Assert.Equal("starter-leve-turnin-copy", copy1.Id);
        Assert.Contains("(Copy)", copy1.Name, StringComparison.Ordinal);
        Assert.Contains(copy1.Edges, e => e.Routing == "step" && e.Label == "Next Iteration");

        var copy2 = repo.Duplicate("starter-leve-turnin");
        Assert.Equal("starter-leve-turnin-copy-2", copy2.Id);

        var custom = repo.Duplicate("starter-leve-turnin", newId: "my-custom-copy", newName: "Custom Name");
        Assert.Equal("my-custom-copy", custom.Id);
        Assert.Equal("Custom Name", custom.Name);
    }

    [Fact]
    public void Duplicate_RejectsMissingSourceInvalidTargetIdOrDuplicateTargetId()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();

        Assert.Throws<InvalidOperationException>(() => repo.Duplicate("nonexistent"));
        Assert.Throws<InvalidOperationException>(() => repo.Duplicate("starter-leve-turnin", newId: "../evil"));
        Assert.Throws<InvalidOperationException>(() => repo.Duplicate("starter-leve-turnin", newId: "starter-leve-turnin"));
    }

    [Fact]
    public void ImportAndExportJson_RoundTripDeduplicateAndOverwriteProperly()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();

        var json = repo.ExportJson("starter-leve-turnin");
        Assert.Contains("starter-leve-turnin", json, StringComparison.Ordinal);

        var importedDedup = repo.ImportJson(json, overwrite: false);
        Assert.Equal("starter-leve-turnin-2", importedDedup.Id);

        var modifiedJson = json.Replace("Starter: Levequest Turn-In Micro-Loop", "Overwritten Name", StringComparison.Ordinal);
        var importedOverwrite = repo.ImportJson(modifiedJson, overwrite: true);
        Assert.Equal("starter-leve-turnin", importedOverwrite.Id);
        Assert.Equal("Overwritten Name", repo.Get("starter-leve-turnin")!.Name);
    }

    [Fact]
    public void ExportJson_ThrowsWhenWorkflowDoesNotExist()
    {
        var repo = new WorkflowRepository(_tempDir);
        Assert.Throws<InvalidOperationException>(() => repo.ExportJson("missing-wf"));
    }

    [Fact]
    public void ImportJson_ThrowsOnMalformedOrInvalidWorkflow()
    {
        var repo = new WorkflowRepository(_tempDir);
        Assert.Throws<InvalidOperationException>(() => repo.ImportJson("{broken"));
        Assert.Throws<InvalidOperationException>(() => repo.ImportJson("""{"schemaVersion":1,"id":"no-start","name":"No Start","nodes":[]}"""));
    }

    [Fact]
    public void ListWithDiagnostics_PopulatesFallbackUpdatedAtUtcForLegacyFilesWithoutTimestamp()
    {
        var repo = new WorkflowRepository(_tempDir);
        const string legacyJson = """
        {
          "schemaVersion": 1,
          "id": "legacy-no-ts",
          "name": "Legacy No TS",
          "nodes": [{ "id": "s", "type": "core.start" }],
          "edges": []
        }
        """;
        File.WriteAllText(Path.Combine(_tempDir, "legacy-no-ts.json"), legacyJson);

        var list = repo.ListWithDiagnostics();
        Assert.Empty(list.Errors);
        var wf = Assert.Single(list.Workflows);
        Assert.NotNull(wf.UpdatedAtUtc);
    }

    [Fact]
    public void ChangedEvent_IsolatesFaultingSubscribers()
    {
        var repo = new WorkflowRepository(_tempDir);
        var secondCalled = false;
        repo.Changed += _ => throw new InvalidOperationException("Subscriber failure");
        repo.Changed += _ => secondCalled = true;

        repo.Save(WorkflowGraphEditor.CreateBlank("iso-sub", "Iso Sub"));
        Assert.True(secondCalled);
    }

    [Fact]
    public async Task ConcurrentSavesAndReads_NeverCorruptFiles()
    {
        var repo = new WorkflowRepository(_tempDir);
        var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            for (var iter = 0; iter < 5; iter++)
            {
                var wf = WorkflowGraphEditor.CreateBlank($"conc-{i}", $"Concurrent {i}-{iter}");
                repo.Save(wf);
                var fetched = repo.Get($"conc-{i}");
                Assert.NotNull(fetched);
                _ = repo.ListAll();
            }
        }));

        await Task.WhenAll(tasks);
        var diag = repo.ListWithDiagnostics();
        Assert.Empty(diag.Errors);
        Assert.Equal(12, diag.Workflows.Count);
    }

    [Fact]
    public void CreateNew_CreatesFreshFileAndRejectsDuplicateIdWithoutOverwriting()
    {
        var repo = new WorkflowRepository(_tempDir);
        var original = WorkflowGraphEditor.CreateBlank("unique-wf", "Original Name", "Keep me");
        var created = repo.CreateNew(original);
        Assert.Equal("unique-wf", created.Id);

        var duplicate = WorkflowGraphEditor.CreateBlank("unique-wf", "Clobber Attempt", "Should fail");
        Assert.Throws<InvalidOperationException>(() => repo.CreateNew(duplicate));

        var loaded = repo.Get("unique-wf");
        Assert.NotNull(loaded);
        Assert.Equal("Original Name", loaded!.Name);
        Assert.Equal("Keep me", loaded.Description);
    }

    [Fact]
    public void SaveAndRename_AtomicallyWritesNewGraphDeletesOldAndEmitsSingleRenamedEvent()
    {
        var repo = new WorkflowRepository(_tempDir);
        var reg = new BuiltInNodeRegistry();
        var original = WorkflowGraphEditor.CreateBlank("old-id", "Old Title");
        repo.Save(original);

        var events = new List<WorkflowRepositoryChangedEventArgs>();
        repo.Changed += e => events.Add(e);

        var (withNode, _) = WorkflowGraphEditor.AddNode(original, reg.GetDefinitions().First(d => d.TypeId == "core.log"));
        var renamed = WorkflowGraphEditor.UpdateMetadata(withNode, newId: "new-id", newName: "New Title");

        var saved = repo.SaveAndRename("old-id", renamed);
        Assert.Equal("new-id", saved.Id);
        Assert.Equal("New Title", saved.Name);
        Assert.Equal(2, saved.Nodes.Count);
        Assert.Null(repo.Get("old-id"));
        Assert.NotNull(repo.Get("new-id"));

        var evt = Assert.Single(events);
        Assert.Equal(WorkflowRepositoryChangeKind.Renamed, evt.Kind);
        Assert.Equal("new-id", evt.WorkflowId);
        Assert.Equal("old-id", evt.PreviousWorkflowId);
    }

    [Fact]
    public void SaveAndRename_RejectsCollidingTargetIdWithoutDeletingSource()
    {
        var repo = new WorkflowRepository(_tempDir);
        var wfA = WorkflowGraphEditor.CreateBlank("wf-a", "Workflow A");
        var wfB = WorkflowGraphEditor.CreateBlank("wf-b", "Workflow B");
        repo.Save(wfA);
        repo.Save(wfB);

        var colliding = WorkflowGraphEditor.UpdateMetadata(wfA, newId: "wf-b", newName: "Collide");
        Assert.Throws<InvalidOperationException>(() => repo.SaveAndRename("wf-a", colliding));

        Assert.NotNull(repo.Get("wf-a"));
        Assert.Equal("Workflow B", repo.Get("wf-b")!.Name);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
