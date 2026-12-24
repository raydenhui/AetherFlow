using AetherFlow.Core.Abstractions;
using AetherFlow.Core.Model;
using AetherFlow.Core.Runtime;

namespace AetherFlow.Core.Nodes;

public sealed class InteractNpcNodeHandler : INodeHandler
{
    private const int DismountPollMs = 80;
    private const int DismountRetryIntervalMs = 600;
    private const int DismountSettleMs = 150;

    public string TypeId => "game.interactNpc";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.interactNpc",
        DisplayName: "Interact NPC",
        Category: "NPC & UI",
        Description: "Targets and interacts with the nearest matching NPC by DataId, dismounting first if enabled, then waits for settle.",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("dataId", "NPC DataId", ParameterFieldType.NpcPicker, WorkflowValue.FromInt(0), true, "Stable NPC DataId (locale-independent). Use Pick Target NPC."),
            new ParameterDefinition("maxDistance", "Max Distance (y)", ParameterFieldType.Float, WorkflowValue.FromDouble(6.0)),
            new ParameterDefinition("dismount", "Dismount First", ParameterFieldType.Bool, WorkflowValue.FromBool(true)),
            new ParameterDefinition("expectedAddon", "Expected Addon (Optional)", ParameterFieldType.AddonPicker, WorkflowValue.FromString(string.Empty), true, "Wait until this addon opens (e.g. Talk, SelectString, GuildLeve)."),
            new ParameterDefinition("settleMs", "Post-Action Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(250))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var dataId = (uint)Math.Max(0, await ctx.GetIntParamAsync("dataId", 0, ct).ConfigureAwait(false));
        if (dataId == 0)
            return NodeResult.Fault("INVALID_NPC", "NPC DataId must be greater than 0.");

        var maxDist = (float)await ctx.GetDoubleParamAsync("maxDistance", 6.0, ct).ConfigureAwait(false);
        var dismount = await ctx.GetBoolParamAsync("dismount", true, ct).ConfigureAwait(false);
        var expectedAddon = await ctx.GetStringParamAsync("expectedAddon", string.Empty, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 250, ct).ConfigureAwait(false), 0, 5000);

        if (dismount)
            await EnsureDismountedAsync(ctx, ct).ConfigureAwait(false);

        var ok = await ctx.Game.TryInteractNpcAsync(dataId, maxDist, dismount, ct).ConfigureAwait(false);
        if (!ok)
            return NodeResult.Fault("NPC_INTERACT_FAILED", $"Could not interact with NPC DataId {dataId} within {maxDist:0.0}y.");

        if (!string.IsNullOrWhiteSpace(expectedAddon))
        {
            while (!await ctx.Game.IsAddonReadyAsync(expectedAddon, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
            }
        }

        if (settleMs > 0)
            await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["dataId"] = WorkflowValue.FromInt(dataId),
            ["expectedAddon"] = WorkflowValue.FromString(expectedAddon)
        });
    }

    private static async Task EnsureDismountedAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var state = await ctx.Game.TryDismountAsync(ct).ConfigureAwait(false);
        if (state == DismountState.NotMounted)
            return;

        ctx.Log("INFO", "Player is mounted; waiting for dismount before interacting with NPC.");

        var lastDismountAttempt = ctx.Time.GetTimestamp();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(DismountPollMs), ctx.Time, ct).ConfigureAwait(false);

            var snapshotMounted = ctx.Game.LatestSnapshot.IsMounted;
            var elapsedMs = ctx.Time.GetElapsedTime(lastDismountAttempt).TotalMilliseconds;

            if (!snapshotMounted || elapsedMs >= DismountRetryIntervalMs)
            {
                state = await ctx.Game.TryDismountAsync(ct).ConfigureAwait(false);
                if (state == DismountState.NotMounted)
                    break;

                lastDismountAttempt = ctx.Time.GetTimestamp();
            }
        }

        // Give the game client a brief settle window after the mount flag clears before interacting.
        await Task.Delay(TimeSpan.FromMilliseconds(DismountSettleMs), ctx.Time, ct).ConfigureAwait(false);
    }
}

public sealed class TalkAdvanceNodeHandler : INodeHandler
{
    public string TypeId => "game.talkAdvance";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.talkAdvance",
        DisplayName: "Advance Talk Dialog",
        Category: "NPC & UI",
        Description: "Advances the Talk dialog addon until closed. Gracefully tolerates TextAdvance auto-skip.",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("skipIfClosed", "Skip If Already Closed", ParameterFieldType.Bool, WorkflowValue.FromBool(true)),
            new ParameterDefinition("settleMs", "Settle Delay (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(250))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var skipIfClosed = await ctx.GetBoolParamAsync("skipIfClosed", true, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 250, ct).ConfigureAwait(false), 50, 3000);
        var clicks = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (!await ctx.Game.IsAddonReadyAsync("Talk", ct).ConfigureAwait(false))
            {
                if (clicks == 0 && !skipIfClosed)
                    return NodeResult.Fault("TALK_NOT_OPEN", "Talk addon was not visible.");
                break;
            }

            await ctx.Game.AdvanceTalkAsync(skipIfClosed, ct).ConfigureAwait(false);
            clicks++;
            await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);
        }

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["advances"] = WorkflowValue.FromInt(clicks)
        });
    }
}

public sealed class SelectMenuNodeHandler : INodeHandler
{
    public string TypeId => "game.selectMenu";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.selectMenu",
        DisplayName: "Select Menu Option",
        Category: "NPC & UI",
        Description: "Clicks an option in SelectString or SelectIconString by regex/text match or index fallback.",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("addonName", "Menu Addon", ParameterFieldType.Select, WorkflowValue.FromString("SelectString"), false, null,
                [new("SelectString", "SelectString"), new("SelectIconString", "SelectIconString")]),
            new ParameterDefinition("textPattern", "Text / Regex Match", ParameterFieldType.String, WorkflowValue.FromString(string.Empty), true, "Preferred: matches button label text."),
            new ParameterDefinition("fallbackIndex", "Fallback Index (-1 disables)", ParameterFieldType.Int, WorkflowValue.FromInt(0)),
            new ParameterDefinition("settleMs", "Post-Click Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(280))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var addonName = await ctx.GetStringParamAsync("addonName", "SelectString", ct).ConfigureAwait(false);
        var pattern = await ctx.GetStringParamAsync("textPattern", string.Empty, ct).ConfigureAwait(false);
        var fallbackIdx = (int)await ctx.GetIntParamAsync("fallbackIndex", 0, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 280, ct).ConfigureAwait(false), 50, 3000);

        while (!await ctx.Game.IsAddonReadyAsync(addonName, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
        }

        var result = await ctx.Game.SelectMenuAsync(
            addonName,
            string.IsNullOrWhiteSpace(pattern) ? null : pattern,
            fallbackIdx >= 0 ? fallbackIdx : null,
            ct).ConfigureAwait(false);

        if (!result.Success)
            return NodeResult.Fault("MENU_SELECT_FAILED", result.Error ?? $"Failed to select menu item in '{addonName}'.");

        await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);
        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["matchedText"] = WorkflowValue.FromString(result.MatchedText ?? string.Empty),
            ["matchedIndex"] = WorkflowValue.FromInt(result.MatchedIndex)
        });
    }
}

public sealed class SelectYesNoNodeHandler : INodeHandler
{
    public string TypeId => "game.selectYesNo";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.selectYesNo",
        DisplayName: "Confirm Yes / No",
        Category: "NPC & UI",
        Description: "Clicks Yes or No on SelectYesno (tolerates YesAlready auto-confirm).",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("accept", "Click Yes (false = No)", ParameterFieldType.Bool, WorkflowValue.FromBool(true)),
            new ParameterDefinition("promptContains", "Prompt Guard (Optional)", ParameterFieldType.String, WorkflowValue.FromString(string.Empty)),
            new ParameterDefinition("skipIfClosed", "Skip If Already Closed", ParameterFieldType.Bool, WorkflowValue.FromBool(true)),
            new ParameterDefinition("settleMs", "Post-Click Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(280))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var accept = await ctx.GetBoolParamAsync("accept", true, ct).ConfigureAwait(false);
        var promptContains = await ctx.GetStringParamAsync("promptContains", string.Empty, ct).ConfigureAwait(false);
        var skipIfClosed = await ctx.GetBoolParamAsync("skipIfClosed", true, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 280, ct).ConfigureAwait(false), 50, 3000);

        var ok = await ctx.Game.SelectYesNoAsync(accept, string.IsNullOrWhiteSpace(promptContains) ? null : promptContains, skipIfClosed, ct).ConfigureAwait(false);
        if (!ok)
            return NodeResult.Fault("YESNO_FAILED", "SelectYesno prompt did not match or was not open.");

        await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);
        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["accepted"] = WorkflowValue.FromBool(accept)
        });
    }
}

public sealed class LeveActionNodeHandler : INodeHandler
{
    public string TypeId => "game.leveAction";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.leveAction",
        DisplayName: "Leve Action",
        Category: "NPC & UI",
        Description: "Accepts a levequest in GuildLeve or clicks Complete on JournalResult.",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("mode", "Action Mode", ParameterFieldType.Select, WorkflowValue.FromString("accept"), false, null,
                [new("accept", "Accept Leve (GuildLeve)"), new("complete", "Complete Turn-In (JournalResult)"), new("close", "Close GuildLeve")]),
            new ParameterDefinition("leveId", "Leve ID (Optional)", ParameterFieldType.Int, WorkflowValue.FromInt(0)),
            new ParameterDefinition("titleContains", "Title Substring", ParameterFieldType.String, WorkflowValue.FromString(string.Empty)),
            new ParameterDefinition("settleMs", "Post-Action Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(300))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var mode = await ctx.GetStringParamAsync("mode", "accept", ct).ConfigureAwait(false);
        var leveId = (uint)Math.Max(0, await ctx.GetIntParamAsync("leveId", 0, ct).ConfigureAwait(false));
        var title = await ctx.GetStringParamAsync("titleContains", string.Empty, ct).ConfigureAwait(false);
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 300, ct).ConfigureAwait(false), 50, 3000);

        var ok = await ctx.Game.LeveActionAsync(mode, leveId, string.IsNullOrWhiteSpace(title) ? null : title, ct).ConfigureAwait(false);
        if (!ok)
            return NodeResult.Fault("LEVE_ACTION_FAILED", $"Leve action '{mode}' failed (leveId={leveId}, title='{title}').");

        await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);
        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["mode"] = WorkflowValue.FromString(mode),
            ["leveId"] = WorkflowValue.FromInt(leveId)
        });
    }
}

public sealed class HandOverItemNodeHandler : INodeHandler
{
    public string TypeId => "game.handOverItem";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.handOverItem",
        DisplayName: "Hand Over Item (Request)",
        Category: "NPC & UI",
        Description: "Places matching HQ/NQ items into the Request turn-in addon and clicks Hand Over.",
        AccentColor: "#ec4899",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs:
        [
            new PortDefinition("exec.out", "Out"),
            new PortDefinition("exec.error", "OnError")
        ],
        Parameters:
        [
            new ParameterDefinition("itemId", "Item ID", ParameterFieldType.ItemPicker, WorkflowValue.FromInt(0)),
            new ParameterDefinition("hqOnly", "Require HQ", ParameterFieldType.Bool, WorkflowValue.FromBool(true)),
            new ParameterDefinition("quantity", "Quantity", ParameterFieldType.Int, WorkflowValue.FromInt(1)),
            new ParameterDefinition("settleMs", "Post-Handover Settle (ms)", ParameterFieldType.Int, WorkflowValue.FromInt(320))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var itemId = (uint)Math.Max(0, await ctx.GetIntParamAsync("itemId", 0, ct).ConfigureAwait(false));
        var hqOnly = await ctx.GetBoolParamAsync("hqOnly", true, ct).ConfigureAwait(false);
        var qty = Math.Max(1, (int)await ctx.GetIntParamAsync("quantity", 1, ct).ConfigureAwait(false));
        var settleMs = Math.Clamp((int)await ctx.GetIntParamAsync("settleMs", 320, ct).ConfigureAwait(false), 50, 3000);

        while (!await ctx.Game.IsAddonReadyAsync("Request", ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(80), ctx.Time, ct).ConfigureAwait(false);
        }

        var ok = await ctx.Game.HandOverItemAsync(itemId, hqOnly, qty, ct).ConfigureAwait(false);
        if (!ok)
            return NodeResult.Fault("HANDOVER_FAILED", $"Failed to hand over item {itemId} (hqOnly={hqOnly}, qty={qty}).");

        await Task.Delay(TimeSpan.FromMilliseconds(settleMs), ctx.Time, ct).ConfigureAwait(false);
        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["itemId"] = WorkflowValue.FromInt(itemId),
            ["quantity"] = WorkflowValue.FromInt(qty)
        });
    }
}

public sealed class CloseAddonsNodeHandler : INodeHandler
{
    public string TypeId => "game.closeAddons";

    public NodeDefinition Definition { get; } = new(
        TypeId: "game.closeAddons",
        DisplayName: "Close Addons",
        Category: "NPC & UI",
        Description: "Closes one or more comma-separated UI addons (useful inside OnError recovery branches).",
        AccentColor: "#ef4444",
        ExecInputs: [new PortDefinition("exec.in", "In")],
        ExecOutputs: [new PortDefinition("exec.out", "Out")],
        Parameters:
        [
            new ParameterDefinition("addonNames", "Addon Names (comma-separated)", ParameterFieldType.AddonPicker, WorkflowValue.FromString("GuildLeve,Request,SelectString,Talk"))
        ]);

    public async Task<NodeResult> ExecuteAsync(NodeExecutionContext ctx, CancellationToken ct)
    {
        var raw = await ctx.GetStringParamAsync("addonNames", string.Empty, ct).ConfigureAwait(false);
        var names = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var closed = names.Length > 0
            ? await ctx.Game.CloseAddonsAsync(names, ct).ConfigureAwait(false)
            : 0;

        return NodeResult.Next("exec.out", new Dictionary<string, WorkflowValue>(StringComparer.Ordinal)
        {
            ["closedCount"] = WorkflowValue.FromInt(closed)
        });
    }
}
