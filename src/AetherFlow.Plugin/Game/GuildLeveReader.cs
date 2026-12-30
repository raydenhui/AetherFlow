using AetherFlow.Core.Nodes;

namespace AetherFlow.Plugin.Game;

/// <summary>
/// Isolated unsafe FFXIVClientStructs reader for the GuildLeve addon tree list and QuestManager leve quests.
/// Main-thread only; invoked strictly through ECommonsGameGateway's MainThreadMicroDispatcher.
/// </summary>
internal static unsafe class GuildLeveReader
{
    public static List<RawOpenLeveEntry> ReadOpenEntries(AddonGuildLeve* gl)
    {
        var entries = new List<RawOpenLeveEntry>();
        if (gl == null || gl->AtkComponentTreeList228 == null)
            return entries;

        var items = gl->AtkComponentTreeList228->Items;
        var count = (int)items.Count;
        for (var i = 0; i < count; i++)
        {
            var item = items[i].Value;
            if (item == null || item->IsHidden)
                continue;

            if (item->Type is not (TreeListItemType.None or TreeListItemType.LastItemInGroup))
                continue;

            uint leveId = 0;
            if (item->UIntValues.Count > 0)
            {
                // GuildLeve leaf rows store the Leve row ID in UIntValues (index 0 or 1 depending on layout).
                for (var u = 0; u < (int)item->UIntValues.Count; u++)
                {
                    var candidate = item->UIntValues[u];
                    if (candidate is > 0 and < 100_000)
                    {
                        leveId = candidate;
                        break;
                    }
                }
            }

            var visibleText = string.Empty;
            if (item->StringValues.Count > 0)
            {
                var strPtr = item->StringValues[0];
                if (strPtr.Value != null)
                    visibleText = strPtr.ToString().Trim();
            }

            if (leveId != 0 || visibleText.Length > 0)
                entries.Add(new RawOpenLeveEntry(leveId, visibleText));
        }

        return entries;
    }

    public static List<uint> ReadAcceptedLeveIds()
    {
        var accepted = new List<uint>();
        var qm = QuestManager.Instance();
        if (qm == null)
            return accepted;

        var leves = qm->LeveQuests;
        for (var i = 0; i < leves.Length; i++)
        {
            var id = (uint)leves[i].LeveId;
            if (id != 0)
                accepted.Add(id);
        }

        return accepted;
    }
}
