using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowRepositoryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-repo-{Guid.NewGuid():N}");

    [Fact]
    public void SavesLoadsListsDeletesAtomicallyWithNoLeftoverTmpFiles()
    {
        var repo = new WorkflowRepository(_tempDir);
        var events = new List<WorkflowRepositoryChangedEventArgs>();
        repo.Changed += _ => throw new InvalidOperationException("subscriber crash isolated");
        repo.Changed += e => events.Add(e);

        repo.EnsureStarterWorkflow();
        repo.EnsureStarterWorkflow(); // Idempotent when workflows already exist

        var all = repo.ListAll();
        Assert.Single(all);
        Assert.Equal("starter-leve-turnin", all[0].Id);
        Assert.Empty(Directory.EnumerateFiles(_tempDir, "*.tmp"));

        IWorkflowResolver resolver = repo;
        var loaded = resolver.Get("starter-leve-turnin");
        Assert.NotNull(loaded);
        Assert.Equal(all[0].Name, loaded!.Name);

        Assert.True(repo.Delete("starter-leve-turnin"));
        Assert.False(repo.Delete("starter-leve-turnin"));
        Assert.Empty(repo.ListAll());

        Assert.Equal(2, events.Count);
        Assert.Equal(WorkflowRepositoryChangeKind.Saved, events[0].Kind);
        Assert.Equal("starter-leve-turnin", events[0].WorkflowId);
        Assert.Equal(WorkflowRepositoryChangeKind.Deleted, events[1].Kind);
        Assert.Equal("starter-leve-turnin", events[1].WorkflowId);
    }

    [Fact]
    public void ListWithDiagnosticsReportsCorruptJsonWithoutBlockingValidWorkflows()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.Save(GraphBuilders.MinimalWorkflow("valid-one", "Valid One"));
        File.WriteAllText(Path.Combine(_tempDir, "broken.json"), "{ this is not valid json");
        File.WriteAllText(Path.Combine(_tempDir, "null-wf.json"), "null");

        var diag = repo.ListWithDiagnostics();
        Assert.Single(diag.Workflows);
        Assert.Equal("valid-one", diag.Workflows[0].Id);
        Assert.Equal(2, diag.Errors.Count);
    }

    [Fact]
    public void RenameMovesWorkflowUpdatesMetadataRaisesChangedAndRejectsCollisions()
    {
        var repo = new WorkflowRepository(_tempDir);
        var events = new List<WorkflowRepositoryChangedEventArgs>();
        repo.Changed += e => events.Add(e);

        repo.Save(GraphBuilders.MinimalWorkflow("old-id", "Old Name"));
        repo.Save(GraphBuilders.MinimalWorkflow("other-id", "Other"));

        var renamed = repo.Rename("old-id", "new-id", "New Name");
        Assert.Equal("new-id", renamed.Id);
        Assert.Equal("New Name", renamed.Name);
        Assert.Null(repo.Get("old-id"));
        Assert.NotNull(repo.Get("new-id"));
        Assert.Empty(Directory.EnumerateFiles(_tempDir, "*.tmp"));

        var renameEvt = Assert.Single(events, e => e.Kind == WorkflowRepositoryChangeKind.Renamed);
        Assert.Equal("new-id", renameEvt.WorkflowId);
        Assert.Equal("old-id", renameEvt.PreviousWorkflowId);

        // Same-ID rename updates display name in place
        var retitled = repo.Rename("new-id", "new-id", "Retitled");
        Assert.Equal("Retitled", retitled.Name);

        // Collision and missing source throw InvalidOperationException
        Assert.Throws<InvalidOperationException>(() => repo.Rename("new-id", "other-id"));
        Assert.Throws<InvalidOperationException>(() => repo.Rename("does-not-exist", "fresh-id"));
    }

    [Fact]
    public void SaveRejectsInvalidWorkflowGraph()
    {
        var repo = new WorkflowRepository(_tempDir);
        var missingStart = new WorkflowGraph { Id = "no-start", Name = "No Start", Nodes = [] };
        Assert.Throws<InvalidOperationException>(() => repo.Save(missingStart));
    }

    [Theory]
    [InlineData("a", true)]
    [InlineData("workflow_1-A", true)]
    [InlineData("1234567890123456789012345678901234567890123456789012345678901234", true)] // 64 chars
    [InlineData("control", true)]
    [InlineData("com10", true)]
    [InlineData("nullify", true)]
    [InlineData("lpt0", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345", false)] // 65 chars
    [InlineData("../escape", false)]
    [InlineData("has space", false)]
    [InlineData("has.dot", false)]
    [InlineData("null\0byte", false)]
    [InlineData("CON", false)]
    [InlineData("prn", false)]
    [InlineData("AUX", false)]
    [InlineData("NUL", false)]
    [InlineData("COM1", false)]
    [InlineData("com9", false)]
    [InlineData("LPT1", false)]
    [InlineData("lpt9", false)]
    public void EnforcesSafeIdBoundaries(string id, bool shouldBeValid)
    {
        Assert.Equal(shouldBeValid, WorkflowGraph.IsValidId(id));

        var repo = new WorkflowRepository(_tempDir);
        if (shouldBeValid)
            Assert.Null(repo.Get(id));
        else
            Assert.Throws<ArgumentException>(() => repo.Get(id));
    }

    [Fact]
    public void Get_ReturnsNullEvictsCacheAndEmitsWarningOnCorruptJson()
    {
        var warnings = new List<string>();
        var repo = new WorkflowRepository(_tempDir, onWarning: warnings.Add);

        var valid = GraphBuilders.MinimalWorkflow("will-corrupt", "Valid First");
        repo.Save(valid);
        Assert.NotNull(repo.Get("will-corrupt"));

        var filePath = Path.Combine(_tempDir, "will-corrupt.json");
        File.WriteAllText(filePath, "{ not valid json");
        // Bump mtime so cache re-reads the corrupted file even on coarse filesystems.
        File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow.AddSeconds(5));

        var result = repo.Get("will-corrupt");
        Assert.Null(result);
        Assert.Single(warnings);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
