using System.Globalization;
using Action = System.Action;

namespace AetherFlow.Plugin.UI;

/// <summary>
/// Shared palette and ImGui layout primitives aligned with Sinophone's clean card-and-sidebar design.
/// </summary>
internal static class UiTheme
{
    public static readonly Vector4 SectionColor = new(1f, 0.82f, 0.38f, 1f);
    public static readonly Vector4 ErrorColor = new(1f, 0.45f, 0.45f, 1f);
    public static readonly Vector4 WarningColor = new(1f, 0.72f, 0.35f, 1f);
    public static readonly Vector4 ActiveGreenColor = new(0.36f, 0.84f, 0.48f, 1f);
    public static readonly Vector4 InfoAccentColor = new(0.45f, 0.70f, 0.96f, 1f);
    public static readonly Vector4 BranchPurpleColor = new(0.68f, 0.50f, 0.96f, 1f);
    public static readonly Vector4 BranchCyanColor = new(0.32f, 0.82f, 0.88f, 1f);
    public static readonly Vector4 MutedTextColor = new(0.65f, 0.67f, 0.72f, 1f);
    public static readonly Vector4 TreeGuideLineColor = new(0.42f, 0.45f, 0.52f, 0.45f);
    public static readonly Vector4 UnreachableMutedColor = new(0.55f, 0.56f, 0.60f, 0.78f);

    public static readonly Vector4 CardHeaderBg = new(0.16f, 0.18f, 0.23f, 0.92f);
    public static readonly Vector4 CardBodyBg = new(0.11f, 0.12f, 0.15f, 0.60f);
    public static readonly Vector4 CategoryHeaderBg = new(0.20f, 0.22f, 0.27f, 0.55f);
    public static readonly Vector4 ChildRowBg = new(0.14f, 0.16f, 0.20f, 0.35f);
    public static readonly Vector4 SidebarNavActiveBg = new(0.24f, 0.42f, 0.64f, 0.65f);

    public static readonly Vector4 AccentButtonBg = new(0.24f, 0.48f, 0.74f, 0.90f);
    public static readonly Vector4 AccentButtonHoverBg = new(0.30f, 0.56f, 0.84f, 0.95f);
    public static readonly Vector4 SuccessButtonBg = new(0.16f, 0.54f, 0.34f, 0.90f);
    public static readonly Vector4 SuccessButtonHoverBg = new(0.21f, 0.65f, 0.41f, 0.95f);
    public static readonly Vector4 DangerButtonBg = new(0.66f, 0.20f, 0.26f, 0.90f);
    public static readonly Vector4 DangerButtonHoverBg = new(0.78f, 0.26f, 0.33f, 0.95f);

    public static float Scale(float px) => px * MathF.Max(0.75f, ImGuiHelpers.GlobalScale);

    public static Vector2 Scale(float x, float y)
    {
        var s = MathF.Max(0.75f, ImGuiHelpers.GlobalScale);
        return new Vector2(x * s, y * s);
    }

    public static float SidebarWidth => Scale(196f);

    public static void DrawCard(
        IFontHandle iconFont,
        string id,
        string title,
        Action drawBody,
        FontAwesomeIcon? icon = null)
    {
        ImGui.PushID(id);
        try
        {
            if (!ImGui.BeginTable("###card", 1,
                    ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.PadOuterX))
            {
                return;
            }

            ImGui.TableNextRow();
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(CardHeaderBg));
            ImGui.TableNextColumn();

            if (icon is { } cardIcon)
            {
                using (iconFont.Push())
                {
                    ImGui.TextColored(SectionColor, cardIcon.ToIconString());
                }

                ImGui.SameLine(0f, Scale(8f));
            }

            ImGui.TextColored(SectionColor, title);

            ImGui.TableNextRow();
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(CardBodyBg));
            ImGui.TableNextColumn();
            drawBody();

            ImGui.EndTable();
        }
        finally
        {
            ImGui.PopID();
        }
    }

    public static void DrawStatusPill(Vector4 color, string label)
    {
        var drawList = ImGui.GetWindowDrawList();
        var cursor = ImGui.GetCursorScreenPos();
        var radius = Scale(4.5f);
        var center = new Vector2(cursor.X + radius, cursor.Y + ImGui.GetTextLineHeight() * 0.5f);
        drawList.AddCircleFilled(center, radius, ImGui.GetColorU32(color));

        ImGui.Dummy(new Vector2(radius * 2f + Scale(2f), ImGui.GetTextLineHeight()));
        ImGui.SameLine(0f, Scale(4f));
        ImGui.TextColored(color, label);
    }

    public static void DrawStatusDot(Vector4 color, float radius = 3.5f)
    {
        var drawList = ImGui.GetWindowDrawList();
        var cursor = ImGui.GetCursorScreenPos();
        var lineHeight = ImGui.GetTextLineHeight();
        var scaledRadius = Scale(radius);
        var center = new Vector2(cursor.X + scaledRadius, cursor.Y + lineHeight * 0.5f);
        drawList.AddCircleFilled(center, scaledRadius, ImGui.GetColorU32(color));
        ImGui.Dummy(new Vector2(scaledRadius * 2f + Scale(4f), lineHeight));
    }

    public static bool DrawAlertBanner(
        IFontHandle iconFont,
        Vector4 color,
        FontAwesomeIcon icon,
        string message,
        string? id = null,
        bool dismissible = false,
        string? dismissTooltip = null)
    {
        var dismissed = false;
        var bg = new Vector4(color.X, color.Y, color.Z, 0.12f);
        ImGui.PushID(id ?? message);
        try
        {
            var flags = dismissible
                ? ImGuiTableFlags.BordersOuter | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.SizingStretchProp
                : ImGuiTableFlags.BordersOuter | ImGuiTableFlags.PadOuterX;
            if (!ImGui.BeginTable("###banner", dismissible ? 2 : 1, flags))
                return false;

            if (dismissible)
            {
                var btnWidth = MathF.Max(
                    Scale(26f),
                    ImGui.CalcTextSize("×").X + ImGui.GetStyle().FramePadding.X * 2f + Scale(4f));
                ImGui.TableSetupColumn("###msg", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("###act", ImGuiTableColumnFlags.WidthFixed, btnWidth);
            }

            ImGui.TableNextRow();
            ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(bg));
            ImGui.TableNextColumn();

            using (iconFont.Push())
            {
                ImGui.TextColored(color, icon.ToIconString());
            }

            ImGui.SameLine(0f, Scale(8f));
            ImGui.PushStyleColor(ImGuiCol.Text, color);
            ImGui.TextWrapped(message);
            ImGui.PopStyleColor();

            if (dismissible)
            {
                ImGui.TableNextColumn();
                var dismissWidth = ImGui.CalcTextSize("×").X + ImGui.GetStyle().FramePadding.X * 2f;
                var availX = ImGui.GetContentRegionAvail().X;
                if (availX > dismissWidth)
                    ImGui.SetCursorPosX(ImGui.GetCursorPosX() + (availX - dismissWidth));

                dismissed = ImGui.SmallButton("×###dismiss");
                if (ImGui.IsItemHovered())
                    DrawWrappedTooltip(dismissTooltip ?? "Dismiss");
            }

            ImGui.EndTable();
        }
        finally
        {
            ImGui.PopID();
        }

        return dismissed;
    }

    public static void DrawWrappedTooltip(string text, float wrapWidth = 380f)
    {
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(Scale(wrapWidth));
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    public static void DrawHelpMarker(string tooltip)
    {
        ImGui.SameLine();
        ImGui.TextDisabled("(?)");
        if (ImGui.IsItemHovered())
            DrawWrappedTooltip(tooltip);
    }

    public static bool DrawAccentButton(string label, Vector2 size = default)
        => DrawColoredButton(label, AccentButtonBg, AccentButtonHoverBg, size);

    public static bool DrawSuccessButton(string label, Vector2 size = default)
        => DrawColoredButton(label, SuccessButtonBg, SuccessButtonHoverBg, size);

    public static bool DrawDangerButton(string label, Vector2 size = default)
        => DrawColoredButton(label, DangerButtonBg, DangerButtonHoverBg, size);

    private static bool DrawColoredButton(string label, Vector4 bg, Vector4 hover, Vector2 size)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, bg);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, hover);
        try
        {
            return ImGui.Button(label, size);
        }
        finally
        {
            ImGui.PopStyleColor(2);
        }
    }

    public static bool DrawSidebarNavItem(
        IFontHandle iconFont,
        string id,
        FontAwesomeIcon icon,
        string label,
        bool selected,
        Vector4? iconColorOverride = null,
        string? badge = null)
    {
        var startPos = ImGui.GetCursorScreenPos();
        var rowHeight = ImGui.GetFrameHeight() + Scale(2f);

        if (selected)
            ImGui.PushStyleColor(ImGuiCol.Header, SidebarNavActiveBg);

        ImGui.PushID(id);
        var clicked = ImGui.Selectable("###nav", selected, ImGuiSelectableFlags.None, new Vector2(0f, rowHeight));
        ImGui.PopID();

        if (selected)
            ImGui.PopStyleColor();

        var rectMin = ImGui.GetItemRectMin();
        var rectMax = ImGui.GetItemRectMax();
        var nextCursor = ImGui.GetCursorScreenPos();

        using (iconFont.Push())
        {
            var iconY = rectMin.Y + (rectMax.Y - rectMin.Y - ImGui.GetTextLineHeight()) * 0.5f;
            ImGui.SetCursorScreenPos(new Vector2(startPos.X + Scale(6f), iconY));
            ImGui.TextColored(iconColorOverride ?? (selected ? SectionColor : MutedTextColor), icon.ToIconString());
        }

        var labelY = rectMin.Y + (rectMax.Y - rectMin.Y - ImGui.GetTextLineHeight()) * 0.5f;
        ImGui.SetCursorScreenPos(new Vector2(startPos.X + Scale(32f), labelY));
        ImGui.TextUnformatted(label);

        if (!string.IsNullOrEmpty(badge))
        {
            var badgeSize = ImGui.CalcTextSize(badge);
            var badgeX = rectMax.X - badgeSize.X - Scale(8f);
            if (badgeX > startPos.X + Scale(36f))
            {
                ImGui.SetCursorScreenPos(new Vector2(badgeX, labelY));
                ImGui.TextColored(selected ? SectionColor : MutedTextColor, badge);
            }
        }

        ImGui.SetCursorScreenPos(nextCursor);
        return clicked;
    }

    public static Vector4 ParseHexColor(string? hex, Vector4 fallback)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return fallback;

        var span = hex.AsSpan().Trim();
        if (span.StartsWith("#"))
            span = span[1..];

        if (span.Length != 6 ||
            !byte.TryParse(span[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
            !byte.TryParse(span[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
            !byte.TryParse(span[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return fallback;
        }

        return new Vector4(r / 255f, g / 255f, b / 255f, 1f);
    }
}
