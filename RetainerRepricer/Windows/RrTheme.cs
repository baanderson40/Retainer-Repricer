using System;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Colors;
using Dalamud.Interface.Utility;

namespace RetainerRepricer.Windows;

/// <summary>
/// Retainer Repricer window themes. Every theme shares the compact rounded layout; only the
/// RR palettes (Emerald &amp; Gold, Ivory &amp; Emerald) replace Dalamud's colours. Push in <c>PreDraw</c>, pop in <c>PostDraw</c>.
/// </summary>
internal sealed class RrTheme
{
    internal const string EmeraldGoldId = "emerald-gold";
    internal const string IvoryEmeraldId = "ivory-emerald";
    internal const string DalamudId = "dalamud";

    // Palette taken from the plugin icon: emerald surfaces, satin gold trim, jade highlights, ivory text.
    internal static readonly RrTheme EmeraldGold = new(EmeraldGoldId, "Emerald & Gold", new Palette(
        Background: 0x101C18, Surface: 0x192B24, Hover: 0x254036, Active: 0x2F5244,
        Header: 0x14241E, Border: 0x3A5A4C, Line: 0x2C4239,
        Text: 0xF2E8D1, Dim: 0xB0B9A9, Gold: 0xD8AD5B, Jade: 0x62C9A2,
        Warn: 0xE0A440, Bad: 0xC9654E, TabSelected: 0x5C4A22,
        Control: 0x223A30, ControlHover: 0x2B4A3D, ControlActive: 0x34584A,
        TableHeader: 0x263D33,
        TitleBg: 0x14241E, TitleActive: 0x2F5244, ScrollGrab: 0x2C4239, Knob: 0xF2E8D1));

    // Light variant: warm ivory surfaces and emerald text. Accents are deeper than the dark theme's so
    // gold headings and pill text keep their contrast on cream; large surfaces stay pale (ImGui draws
    // title text in the shared text colour, so an emerald title bar would hide it).
    internal static readonly RrTheme IvoryEmerald = new(IvoryEmeraldId, "Ivory & Emerald", new Palette(
        Background: 0xF4EEE1, Surface: 0xFFFBF2, Hover: 0xE8DFCB, Active: 0xDED2B7,
        Header: 0xFBF6EA, Border: 0xC7B993, Line: 0xE3D9C3,
        Text: 0x1C2C25, Dim: 0x69756A, Gold: 0xA2761C, Jade: 0x1E8763,
        Warn: 0xB26A10, Bad: 0xB0442E, TabSelected: 0xE9D6A3,
        Control: 0xF1EBDD, ControlHover: 0xE8DFCB, ControlActive: 0xDED2B7,
        TableHeader: 0xECE3CD,
        TitleBg: 0xE6DCC4, TitleActive: 0xDCCBA0, ScrollGrab: 0xC7B993, Knob: 0xFFFFFF));

    internal static readonly RrTheme Dalamud = new(DalamudId, "Dalamud", null);

    internal static readonly RrTheme[] All = [EmeraldGold, IvoryEmerald, Dalamud];

    /// <summary>Theme used by the shared helpers for the window currently being drawn.</summary>
    internal static RrTheme Current { get; private set; } = EmeraldGold;

    internal static RrTheme Get(string? id) => id switch
    {
        DalamudId => Dalamud,
        IvoryEmeraldId => IvoryEmerald,
        _ => EmeraldGold,
    };

    internal string Id { get; }
    internal string Label { get; }

    private readonly Palette? _palette;
    private readonly (ImGuiCol Slot, Vector4 Color)[] _colors;
    private int _pushedColors;
    private int _pushedVars;
    private RrTheme? _previous;

    private RrTheme(string id, string label, Palette? palette)
    {
        Id = id;
        Label = label;
        _palette = palette;
        _colors = palette is { } p ? BuildColors(p) : [];
    }

    // Accent colours used by cards, pills, switches and segmented controls.
    internal Vector4 Text => _palette is { } p ? Rgb(p.Text) : ImGui.GetStyle().Colors[(int)ImGuiCol.Text];
    internal Vector4 Dim => _palette is { } p ? Rgb(p.Dim) : ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled];
    internal Vector4 Gold => _palette is { } p ? Rgb(p.Gold) : ImGuiColors.DalamudYellow;
    internal Vector4 Jade => _palette is { } p ? Rgb(p.Jade) : ImGuiColors.HealerGreen;
    internal Vector4 Warn => _palette is { } p ? Rgb(p.Warn) : ImGuiColors.DalamudOrange;
    internal Vector4 Bad => _palette is { } p ? Rgb(p.Bad) : ImGuiColors.DalamudRed;
    internal Vector4 Card => _palette is { } p
        ? Rgb(p.Surface)
        : Blend(ImGui.GetStyle().Colors[(int)ImGuiCol.WindowBg], new Vector4(1f, 1f, 1f, 1f), 0.05f);
    internal Vector4 CardBorder => _palette is { } p ? Rgb(p.Line) : ImGui.GetStyle().Colors[(int)ImGuiCol.Border];
    internal Vector4 Track => _palette is { } p ? Rgb(p.Control) : ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBgActive];
    internal Vector4 TrackHover => _palette is { } p ? Rgb(p.ControlHover) : ImGui.GetStyle().Colors[(int)ImGuiCol.FrameBgHovered];
    // Resting fill and border for buttons, combo fields and text inputs.
    internal Vector4 Control => _palette is { } p ? Rgb(p.Control) : ImGui.GetStyle().Colors[(int)ImGuiCol.Button];
    internal Vector4 ControlBorder => _palette is { } p ? Rgb(p.Border) : ImGui.GetStyle().Colors[(int)ImGuiCol.Border];
    // Table header band, label and divider colours.
    internal Vector4 HeaderBand => _palette is { } p ? Rgb(p.TableHeader) : ImGui.GetStyle().Colors[(int)ImGuiCol.TableHeaderBg];
    internal Vector4 HeaderLabel => Dim;
    // Switch knob while on: must stand off the jade track in both light and dark palettes.
    internal Vector4 Knob => _palette is { } p ? Rgb(p.Knob) : Text;
    internal Vector4 HeaderDivider => Gold with { W = 0.35f };

    internal void Push()
    {
        _previous = Current;
        Current = this;
        RrUi.ResetCards();

        var s = ImGuiHelpers.GlobalScale;
        _pushedVars = 0;
        PushVar(ImGuiStyleVar.WindowRounding, 6f * s);
        PushVar(ImGuiStyleVar.ChildRounding, 5f * s);
        PushVar(ImGuiStyleVar.PopupRounding, 5f * s);
        PushVar(ImGuiStyleVar.FrameRounding, 4f * s);
        PushVar(ImGuiStyleVar.GrabRounding, 4f * s);
        PushVar(ImGuiStyleVar.TabRounding, 4f * s);
        PushVar(ImGuiStyleVar.ScrollbarRounding, 6f * s);
        PushVar(ImGuiStyleVar.WindowPadding, new Vector2(10f * s, 8f * s));
        PushVar(ImGuiStyleVar.FramePadding, new Vector2(6f * s, 3f * s));
        PushVar(ImGuiStyleVar.ItemSpacing, new Vector2(6f * s, 5f * s));
        PushVar(ImGuiStyleVar.ItemInnerSpacing, new Vector2(5f * s, 4f * s));
        PushVar(ImGuiStyleVar.CellPadding, new Vector2(5f * s, 3f * s));
        // RR palettes outline every frame so fields and buttons stand off the cards; Dalamud is unchanged.
        if (_palette is not null)
            PushVar(ImGuiStyleVar.FrameBorderSize, Math.Max(1f, MathF.Round(s)));

        foreach (var (slot, color) in _colors)
            ImGui.PushStyleColor(slot, color);
        _pushedColors = _colors.Length;
    }

    internal void Pop()
    {
        if (_pushedColors > 0)
            ImGui.PopStyleColor(_pushedColors);
        if (_pushedVars > 0)
            ImGui.PopStyleVar(_pushedVars);
        _pushedColors = 0;
        _pushedVars = 0;
        Current = _previous ?? EmeraldGold;
        _previous = null;
    }

    /// <summary>Theme-aware log severity colours.</summary>
    internal Vector4 LogColor(Services.PluginLogLevel level)
        => level switch
        {
            Services.PluginLogLevel.Error => Bad,
            Services.PluginLogLevel.Warning => Warn,
            Services.PluginLogLevel.Debug => _palette is null ? new Vector4(0.75f, 0.82f, 1f, 1f) : Jade,
            Services.PluginLogLevel.Verbose => Dim,
            _ => Text,
        };

    private void PushVar(ImGuiStyleVar slot, float value)
    {
        ImGui.PushStyleVar(slot, value);
        _pushedVars++;
    }

    private void PushVar(ImGuiStyleVar slot, Vector2 value)
    {
        ImGui.PushStyleVar(slot, value);
        _pushedVars++;
    }

    private static (ImGuiCol Slot, Vector4 Color)[] BuildColors(Palette p)
    {
        var bg = Rgb(p.Background);
        var surface = Rgb(p.Surface);
        var hover = Rgb(p.Hover);
        var active = Rgb(p.Active);
        var header = Rgb(p.Header);
        var border = Rgb(p.Border);
        var line = Rgb(p.Line);
        var text = Rgb(p.Text);
        var dim = Rgb(p.Dim);
        var gold = Rgb(p.Gold);
        var jade = Rgb(p.Jade);
        var tabSelected = Rgb(p.TabSelected);
        var control = Rgb(p.Control);
        var controlHover = Rgb(p.ControlHover);
        var controlActive = Rgb(p.ControlActive);
        return
        [
            (ImGuiCol.Text, text), (ImGuiCol.TextDisabled, dim),
            (ImGuiCol.WindowBg, bg), (ImGuiCol.ChildBg, Vector4.Zero), (ImGuiCol.PopupBg, Rgb(p.Header)),
            (ImGuiCol.TitleBg, Rgb(p.TitleBg)), (ImGuiCol.TitleBgActive, Rgb(p.TitleActive)), (ImGuiCol.TitleBgCollapsed, Rgb(p.TitleBg)),
            (ImGuiCol.MenuBarBg, header),
            (ImGuiCol.Border, border), (ImGuiCol.BorderShadow, Vector4.Zero),
            (ImGuiCol.FrameBg, control), (ImGuiCol.FrameBgHovered, controlHover), (ImGuiCol.FrameBgActive, controlActive),
            (ImGuiCol.Button, control), (ImGuiCol.ButtonHovered, controlHover), (ImGuiCol.ButtonActive, controlActive),
            (ImGuiCol.Header, control), (ImGuiCol.HeaderHovered, controlHover), (ImGuiCol.HeaderActive, controlActive),
            (ImGuiCol.Tab, control), (ImGuiCol.TabHovered, controlHover), (ImGuiCol.TabActive, tabSelected),
            (ImGuiCol.TabUnfocused, control), (ImGuiCol.TabUnfocusedActive, tabSelected),
            (ImGuiCol.Separator, line), (ImGuiCol.SeparatorHovered, border), (ImGuiCol.SeparatorActive, gold),
            (ImGuiCol.TableHeaderBg, Rgb(p.TableHeader)), (ImGuiCol.TableBorderStrong, line), (ImGuiCol.TableBorderLight, line),
            (ImGuiCol.TableRowBg, Vector4.Zero), (ImGuiCol.TableRowBgAlt, surface with { W = 0.55f }),
            (ImGuiCol.CheckMark, jade), (ImGuiCol.SliderGrab, gold with { W = 0.75f }), (ImGuiCol.SliderGrabActive, gold),
            (ImGuiCol.ResizeGrip, line), (ImGuiCol.ResizeGripHovered, border), (ImGuiCol.ResizeGripActive, gold),
            (ImGuiCol.ScrollbarBg, bg), (ImGuiCol.ScrollbarGrab, Rgb(p.ScrollGrab)),
            (ImGuiCol.ScrollbarGrabHovered, border), (ImGuiCol.ScrollbarGrabActive, gold),
            (ImGuiCol.TextSelectedBg, gold with { W = 0.28f }),
            (ImGuiCol.DragDropTarget, gold),
            (ImGuiCol.NavHighlight, gold),
            (ImGuiCol.ModalWindowDimBg, new Vector4(0.02f, 0.05f, 0.04f, 0.55f)),
        ];
    }

    internal static Vector4 Blend(Vector4 from, Vector4 to, float t)
        => Vector4.Lerp(from, to, t) with { W = 1f };

    private static Vector4 Rgb(uint rgb) => new(
        ((rgb >> 16) & 0xff) / 255f, ((rgb >> 8) & 0xff) / 255f, (rgb & 0xff) / 255f, 1f);

    private readonly record struct Palette(
        uint Background, uint Surface, uint Hover, uint Active, uint Header, uint Border, uint Line,
        uint Text, uint Dim, uint Gold, uint Jade, uint Warn, uint Bad, uint TabSelected,
        uint Control, uint ControlHover, uint ControlActive, uint TableHeader,
        uint TitleBg, uint TitleActive, uint ScrollGrab, uint Knob);
}
