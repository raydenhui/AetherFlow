namespace AetherFlow.Tests;

internal static class RepoPaths
{
    public static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AetherFlow.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException(
            $"Could not locate AetherFlow.sln walking up from '{AppContext.BaseDirectory}'.");
    }

    public static string PathFromRoot(params string[] segments)
    {
        var all = new string[segments.Length + 1];
        all[0] = FindRepoRoot();
        Array.Copy(segments, 0, all, 1, segments.Length);
        return Path.Combine(all);
    }
}
