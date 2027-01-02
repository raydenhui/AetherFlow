using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AetherFlow.Tests;

public sealed class WebAssetsContractTests
{
    private static readonly string[] RequiredAssets =
    [
        "index.html",
        "styles.css",
        "app.js",
        "graph-store.js",
        "node-catalog.js",
        "ws-client.js",
        "studio-helpers.js",
        "dashboard-view.js",
        "inspector-view.js",
        "modals-view.js",
        "canvas-view.js",
        "remote.html",
        "remote.css",
        "remote.js",
        "remote-helpers.js",
        "icon.png"
    ];

    [Fact]
    public void RequiredWebAssetsExistOnDisk()
    {
        var webDir = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web");
        foreach (var asset in RequiredAssets)
        {
            var fullPath = Path.Combine(webDir, asset);
            Assert.True(File.Exists(fullPath), $"Missing required web editor asset: {fullPath}");
            Assert.True(new FileInfo(fullPath).Length > 0, $"Web editor asset is empty: {fullPath}");
        }
    }

    [Fact]
    public void IndexHtmlLocalScriptAndStylesheetReferencesResolveToDiskAndUseNoCdns()
    {
        var webDir = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web");
        var html = File.ReadAllText(Path.Combine(webDir, "index.html"));

        // Must never load external CDN scripts or stylesheets
        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);

        var scriptMatches = Regex.Matches(html, @"<script\b[^>]*\bsrc\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        Assert.NotEmpty(scriptMatches);
        foreach (Match m in scriptMatches)
        {
            var rel = m.Groups[1].Value.TrimStart('/');
            Assert.True(File.Exists(Path.Combine(webDir, rel)), $"index.html references missing script '{rel}'.");
        }

        var linkMatches = Regex.Matches(html, @"<link\b[^>]*\bhref\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        Assert.NotEmpty(linkMatches);
        foreach (Match m in linkMatches)
        {
            var rel = m.Groups[1].Value.TrimStart('/');
            Assert.True(File.Exists(Path.Combine(webDir, rel)), $"index.html references missing stylesheet '{rel}'.");
        }

        var imgMatches = Regex.Matches(html, @"<img\b[^>]*\bsrc\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        Assert.NotEmpty(imgMatches);
        foreach (Match m in imgMatches)
        {
            var rel = m.Groups[1].Value.TrimStart('/');
            Assert.True(File.Exists(Path.Combine(webDir, rel)), $"index.html references missing image '{rel}'.");
        }

        Assert.Contains(@"<script type=""module"" src=""/app.js"">", html, StringComparison.Ordinal);
    }

    [Fact]
    public void RemoteHtmlAndCss_HaveNoExternalUrlsSingleH1AndLocalAssetsResolve()
    {
        var webDir = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web");
        var html = File.ReadAllText(Path.Combine(webDir, "remote.html"));
        var css = File.ReadAllText(Path.Combine(webDir, "remote.css"));

        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", css, StringComparison.OrdinalIgnoreCase);

        Assert.Single(Regex.Matches(html, @"<h1\b", RegexOptions.IgnoreCase));

        var scriptMatches = Regex.Matches(html, @"<script\b[^>]*\bsrc\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        Assert.NotEmpty(scriptMatches);
        foreach (Match m in scriptMatches)
        {
            var rel = m.Groups[1].Value.TrimStart('/');
            Assert.True(File.Exists(Path.Combine(webDir, rel)), $"remote.html references missing script '{rel}'.");
        }

        var linkMatches = Regex.Matches(html, @"<link\b[^>]*\bhref\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        Assert.NotEmpty(linkMatches);
        foreach (Match m in linkMatches)
        {
            var rel = m.Groups[1].Value.TrimStart('/');
            Assert.True(File.Exists(Path.Combine(webDir, rel)), $"remote.html references missing stylesheet or icon '{rel}'.");
        }

        var imgMatches = Regex.Matches(html, @"<img\b[^>]*\bsrc\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
        Assert.NotEmpty(imgMatches);
        foreach (Match m in imgMatches)
        {
            var rel = m.Groups[1].Value.TrimStart('/');
            Assert.True(File.Exists(Path.Combine(webDir, rel)), $"remote.html references missing image '{rel}'.");
        }

        Assert.Contains(@"<script type=""module"" src=""/remote.js"">", html, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedWebIconIsValidPngAndHasPngContentType()
    {
        var webIcon = File.ReadAllBytes(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web", "icon.png"));
        Assert.True(webIcon.Length >= 8, "Embedded web icon.png is too small to be a valid PNG.");
        Assert.Equal(0x89, webIcon[0]);
        Assert.Equal(0x50, webIcon[1]);
        Assert.Equal(0x4E, webIcon[2]);
        Assert.Equal(0x47, webIcon[3]);

        var pluginCs = File.ReadAllText(RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Plugin.cs"));
        Assert.Contains("\".png\" => \"image/png\"", pluginCs, StringComparison.Ordinal);
    }

    [Fact]
    public void PluginCsprojEmbedsAllWebResources()
    {
        var csprojPath = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "AetherFlow.Plugin.csproj");
        var doc = XDocument.Load(csprojPath);
        var embedded = doc.Descendants("EmbeddedResource")
            .Select(e => e.Attribute("Include")?.Value ?? string.Empty)
            .ToList();

        Assert.Contains(embedded, inc =>
            inc.Equals(@"Resources\Web\**\*.*", StringComparison.OrdinalIgnoreCase) ||
            inc.Equals("Resources/Web/**/*.*", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AppJsImportsGraphStoreAndUsesNoBrowserPromptOrConfirm()
    {
        var webDir = RepoPaths.PathFromRoot("src", "AetherFlow.Plugin", "Resources", "Web");
        var src = File.ReadAllText(Path.Combine(webDir, "app.js"));

        Assert.Contains("./graph-store.js", src, StringComparison.Ordinal);
        Assert.Contains("./node-catalog.js", src, StringComparison.Ordinal);
        Assert.Contains("./ws-client.js", src, StringComparison.Ordinal);
        Assert.Contains("./studio-helpers.js", src, StringComparison.Ordinal);
        Assert.Contains("./dashboard-view.js", src, StringComparison.Ordinal);
        Assert.Contains("./inspector-view.js", src, StringComparison.Ordinal);
        Assert.Contains("./modals-view.js", src, StringComparison.Ordinal);
        Assert.Contains("./canvas-view.js", src, StringComparison.Ordinal);

        foreach (var jsPath in Directory.EnumerateFiles(webDir, "*.js", SearchOption.AllDirectories))
        {
            var js = File.ReadAllText(jsPath);
            Assert.DoesNotMatch(@"(?<![.\w])(?:window\.)?prompt\s*\(", js);
            Assert.DoesNotMatch(@"(?<![.\w])(?:window\.)?confirm\s*\(", js);
        }
    }

    [Fact]
    public void CiWorkflowEnforcesMinimumTestFloorAndNodeJsChecks()
    {
        var ciPath = RepoPaths.PathFromRoot(".github", "workflows", "ci.yml");
        var yml = File.ReadAllText(ciPath);

        Assert.Contains("MINIMUM_VALIDATION_TESTS", yml, StringComparison.Ordinal);
        Assert.Contains("node --check", yml, StringComparison.Ordinal);
        Assert.Contains("node --test", yml, StringComparison.Ordinal);
    }
}
