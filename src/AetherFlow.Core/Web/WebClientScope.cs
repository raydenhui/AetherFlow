namespace AetherFlow.Core.Web;

/// <summary>
/// Distinguishes full loopback Web Studio sessions from scoped LAN Phone Remote sessions.
/// </summary>
public enum WebClientScope
{
    LocalStudio,
    RemoteRunner
}

/// <summary>
/// Fail-closed allowlists restricting static assets, RPC methods, and push events on remote sessions.
/// </summary>
public static class RemoteAccessPolicy
{
    private static readonly HashSet<string> AllowedRemoteAssets = new(StringComparer.OrdinalIgnoreCase)
    {
        "remote.html",
        "remote.css",
        "remote.js",
        "remote-helpers.js",
        "ws-client.js",
        "studio-helpers.js",
        "icon.png",
        "favicon.svg"
    };

    private static readonly HashSet<string> AlwaysAllowedRemoteMethods = new(StringComparer.Ordinal)
    {
        "workflow.list",
        "workflow.get",
        "run.start",
        "run.pause",
        "run.resume",
        "run.stop",
        "run.logs",
        "run.history",
        "history.list",
        "history.get",
        "game.status",
        "triggers.status",
        "i18n.getBundle",
        "remote.sessionInfo"
    };

    private static readonly HashSet<string> DebugStepRemoteMethods = new(StringComparer.Ordinal)
    {
        "run.step",
        "run.stepInto",
        "run.stepOut",
        "debug.setBreakpoints"
    };

    private static readonly HashSet<string> AllowedRemoteEvents = new(StringComparer.Ordinal)
    {
        "run.state",
        "run.log",
        "game.status",
        "workflow.changed",
        "history.changed",
        "triggers.state",
        "triggers.fired",
        "remote.paired",
        "remote.revoked"
    };

    public static bool IsStaticAssetAllowed(WebClientScope scope, string assetPath)
    {
        if (scope == WebClientScope.LocalStudio)
            return true;

        if (string.IsNullOrWhiteSpace(assetPath))
            return false;

        var normalized = assetPath.TrimStart('/');
        return AllowedRemoteAssets.Contains(normalized);
    }

    public static bool IsMethodAllowed(
        WebClientScope scope,
        string method,
        bool allowTriggerArming,
        bool allowDebugStep,
        bool? triggersSetArmedValue = null)
    {
        if (scope == WebClientScope.LocalStudio)
            return true;

        if (string.IsNullOrEmpty(method))
            return false;

        if (AlwaysAllowedRemoteMethods.Contains(method))
            return true;

        if (DebugStepRemoteMethods.Contains(method))
            return allowDebugStep;

        // Disarming stays allowed even when remote arming is disabled so phones can always act as a safety brake.
        if (string.Equals(method, "triggers.setArmed", StringComparison.Ordinal))
            return triggersSetArmedValue == false || allowTriggerArming;

        if (string.Equals(method, "triggers.setWorkflowEnabled", StringComparison.Ordinal))
            return allowTriggerArming;

        return false;
    }

    public static bool IsEventAllowed(WebClientScope scope, string eventName)
    {
        if (scope == WebClientScope.LocalStudio)
            return true;

        return !string.IsNullOrEmpty(eventName) && AllowedRemoteEvents.Contains(eventName);
    }
}
