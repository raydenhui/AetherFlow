using AetherFlow.Core.Storage;

namespace AetherFlow.Tests;

public sealed class WorkflowRepositoryTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"aetherflow-tests-{Guid.NewGuid():N}");

    [Fact]
    public void SavesLoadsListsAndDeletesAtomically()
    {
        var repo = new WorkflowRepository(_tempDir);
        repo.EnsureStarterWorkflow();

        var all = repo.ListAll();
        Assert.Single(all);
        Assert.Equal("starter-leve-turnin", all[0].Id);

        var loaded = repo.Get("starter-leve-turnin");
        Assert.NotNull(loaded);
        Assert.Equal(all[0].Name, loaded!.Name);

        Assert.True(repo.Delete("starter-leve-turnin"));
        Assert.Empty(repo.ListAll());
    }

    [Fact]
    public void RejectsUnsafeWorkflowIds()
    {
        var repo = new WorkflowRepository(_tempDir);
        Assert.Throws<ArgumentException>(() => repo.Get("../escape"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }
}
