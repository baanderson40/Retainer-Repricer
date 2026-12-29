using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;

using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;

namespace RetainerRepricer.Windows;

/// <summary>
/// Shared Retainer Repricer widgets: rounded cards, read-only pills, switches, segmented controls
/// and section headers. Colours come from <see cref="RrTheme.Current"/>.
/// </summary>
internal static class RrUi
{
    // WindowPos identifies the owning window: popups opened inside a card must not inherit its edges.
    private readonly record struct CardFrame(uint Id, Vector2 Min, float Right, float Inset, Vector2 WindowPos);

    private static readonly Stack<CardFrame> Cards = new();
    // Card heights from the previous frame, so the background can be drawn before the content.
    private static readonly Dictionary<uint, float> CardHeights = new();

    private static float Scale => ImGuiHelpers.GlobalScale;
    private static RrTheme Theme => RrTheme.Current;

    internal static float Rounding => 5f * Scale;

    /// <summary>Drop any card left open by an early return in the previous window.</summary>
    internal static void ResetCards() => Cards.Clear();

    /// <summary>The innermost open card belonging to the current window, if any.</summary>
    private static CardFrame? CurrentCard()
        => Cards.Count > 0 && Cards.Peek().WindowPos == ImGui.GetWindowPos() ? Cards.Peek() : null;

    // ---------------------------------------------------------------- cards

    /// <summary>
    /// Open a rounded card with an optional icon header. Pair with <see cref="EndCard"/>.
    /// Content keeps the current ID stack, so popups and inputs inside are unaffected.
    /// </summary>
    internal static void BeginCard(
        string id,
        FontAwesomeIcon? icon = null,
        string? title = null,
        string? subtitle = null,
        string? pill = null,
        Vector4? pillColor = null,
        string? pillTooltip = null,
        Configuration? config = null)
    {
        var s = Scale;
        var style = ImGui.GetStyle();
        var key = ImGui.GetID($"##rr_card_{id}");
        var start = ImGui.GetCursorScreenPos();
        // Top-level cards borrow half of the window padding so content stays aligned with the window.
        var inCard = CurrentCard() is not null;
        var inset = !inCard ? MathF.Floor(style.WindowPadding.X * 0.5f) : 0f;
        var min = new Vector2(start.X - inset, start.Y);
        var right = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X + inset;
        if (inCard)
            right = start.X + ImGui.GetContentRegionAvail().X;

        if (CardHeights.TryGetValue(key, out var height) && height > 0f)
        {
            var dl = ImGui.GetWindowDrawList();
            var max = new Vector2(right, min.Y + height);
            dl.PushClipRect(ImGui.GetWindowPos(), ImGui.GetWindowPos() + ImGui.GetWindowSize(), true);
            dl.AddRectFilled(min, max, ImGui.GetColorU32(Theme.Card), Rounding);
            dl.AddRect(min, max, ImGui.GetColorU32(Theme.CardBorder), Rounding);
            dl.PopClipRect();
        }

        Cards.Push(new CardFrame(key, min, right, inset, ImGui.GetWindowPos()));
        var pad = 8f * s;
        ImGui.SetCursorScreenPos(new Vector2(start.X + pad - inset, start.Y + pad * 0.85f));
        ImGui.Indent(pad - inset);
        ImGui.BeginGroup();

        if (title is not null)
        {
            HeaderLine(icon, title);
            if (pill is not null)
                RightAlignedPill(pill, pillColor, frameAligned: false, pillTooltip, config);
            if (!string.IsNullOrEmpty(subtitle))
            {
                TruncatedText(subtitle, right - pad - ImGui.GetWindowPos().X, Theme.Dim);
            }
            ImGui.Dummy(new Vector2(1f, 1f * s));
        }
    }

    /// <summary>
    /// Right content edge in window-local coordinates: the open card's inner edge (same padding as its left),
    /// or the window's content edge outside cards.
    /// </summary>
    internal static float ContentRight()
    {
        if (CurrentCard() is not { } card)
            return ImGui.GetWindowContentRegionMax().X;
        return card.Right - 8f * Scale - ImGui.GetWindowPos().X;
    }

    /// <summary>Width from the cursor to <see cref="ContentRight"/>; use instead of -1 widths inside cards.</summary>
    internal static float AvailableWidth()
        => Math.Max(1f, ContentRight() - ImGui.GetCursorPosX());

    internal static void EndCard()
    {
        if (Cards.Count == 0)
            return;

        var s = Scale;
        var frame = Cards.Pop();
        var pad = 8f * s;
        ImGui.EndGroup();
        ImGui.Unindent(pad - frame.Inset);
        var bottom = ImGui.GetItemRectMax().Y + pad * 0.85f;
        CardHeights[frame.Id] = bottom - frame.Min.Y;
        ImGui.SetCursorScreenPos(new Vector2(frame.Min.X + frame.Inset, bottom));
        ImGui.Dummy(new Vector2(1f, 5f * s));
    }

    // ---------------------------------------------------------------- buttons and layout

    /// <summary>Continue on the current line when <paramref name="width"/> still fits before the content edge.</summary>
    internal static void SameLineIfFits(float width)
    {
        ImGui.SameLine();
        if (ContentRight() - ImGui.GetCursorPosX() < width)
            ImGui.NewLine();
    }

    /// <summary>Width of a regular button for <paramref name="label"/> (text before any <c>##</c>).</summary>
    internal static float ButtonWidth(string label)
        => ImGui.CalcTextSize(VisibleLabel(label)).X + ImGui.GetStyle().FramePadding.X * 2f;

    /// <summary>Button tinted with <paramref name="color"/>; optional border colour (used for "mixed" states).</summary>
    internal static bool TintButton(string label, Vector4 color, Vector2 size = default, Vector4? border = null)
    {
        ImGui.PushStyleColor(ImGuiCol.Button, Tint(color, 0.30f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, Tint(color, 0.45f));
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, Tint(color, 0.60f));
        ImGui.PushStyleColor(ImGuiCol.Border, border ?? Tint(color, 0.70f));
        var clicked = ImGui.Button(label, size);
        ImGui.PopStyleColor(4);
        return clicked;
    }

    /// <summary>Copper-red button for destructive actions (delete, sell).</summary>
    internal static bool DangerButton(string label, Vector2 size = default)
        => TintButton(label, Theme.Bad, size);

    /// <summary>
    /// Dropdown-style button: label left, optional pill and arrow right. While <paramref name="open"/>,
    /// the label and arrow turn gold and the arrow flips, matching the Sell List item rows.
    /// </summary>
    internal static bool DropdownButton(string id, string label, Vector2 size, bool open, string? pill = null, Vector4? pillColor = null)
    {
        var clicked = ImGui.Button(id, size);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var style = ImGui.GetStyle();
        var dl = ImGui.GetWindowDrawList();
        var textColor = ImGui.GetColorU32(open ? Theme.Gold : ImGui.GetStyle().Colors[(int)ImGuiCol.Text]);
        var arrow = open ? "▲" : "▼";
        var arrowSize = ImGui.CalcTextSize(arrow);
        var arrowX = max.X - style.FramePadding.X - arrowSize.X;
        var right = arrowX - style.ItemInnerSpacing.X;
        if (pill is not null)
        {
            var pillSize = PillSize(pill);
            var pillX = right - pillSize.X;
            if (pillX > min.X + style.FramePadding.X)
            {
                DrawPill(dl, new Vector2(pillX, min.Y + (size.Y - pillSize.Y) * 0.5f), pill, pillColor ?? Theme.Gold);
                right = pillX - style.ItemInnerSpacing.X;
            }
        }
        var textSize = ImGui.CalcTextSize(label);
        var textMin = new Vector2(min.X + style.FramePadding.X, min.Y);
        dl.PushClipRect(textMin, new Vector2(Math.Max(textMin.X, right), max.Y), true);
        dl.AddText(new Vector2(textMin.X, min.Y + (size.Y - textSize.Y) * 0.5f), textColor, label);
        dl.PopClipRect();
        dl.AddText(new Vector2(arrowX, min.Y + (size.Y - arrowSize.Y) * 0.5f), textColor, arrow);
        return clicked;
    }

    /// <summary>Regular-height button with a pill inside after its label (e.g. "Filters · 2 active").</summary>
    internal static bool ButtonWithPill(string id, string label, string? pill, Vector4? pillColor = null)
    {
        var style = ImGui.GetStyle();
        var textWidth = ImGui.CalcTextSize(label).X;
        var pillWidth = pill is null ? 0f : PillSize(pill).X + style.ItemInnerSpacing.X;
        var size = new Vector2(textWidth + pillWidth + style.FramePadding.X * 2f, ImGui.GetFrameHeight());
        var clicked = ImGui.Button(id, size);
        var min = ImGui.GetItemRectMin();
        var dl = ImGui.GetWindowDrawList();
        var textY = min.Y + (size.Y - ImGui.GetTextLineHeight()) * 0.5f;
        dl.AddText(new Vector2(min.X + style.FramePadding.X, textY), ImGui.GetColorU32(ImGuiCol.Text), label);
        if (pill is not null)
        {
            var pillSize = PillSize(pill);
            DrawPill(dl,
                new Vector2(min.X + style.FramePadding.X + textWidth + style.ItemInnerSpacing.X, min.Y + (size.Y - pillSize.Y) * 0.5f),
                pill, pillColor ?? Theme.Gold);
        }
        return clicked;
    }

    /// <summary>
    /// Right-aligned "‹ 1/12 ›" pager on the current line (wraps to its own line when it doesn't fit).
    /// </summary>
    internal static void Pager(string id, ref int page, int pageCount)
    {
        pageCount = Math.Max(1, pageCount);
        page = Math.Clamp(page, 0, pageCount - 1);
        var style = ImGui.GetStyle();
        var left = FontAwesomeIcon.ChevronLeft.ToIconString();
        var rightIcon = FontAwesomeIcon.ChevronRight.ToIconString();
        ImGui.PushFont(UiBuilder.IconFont);
        var iconButton = Math.Max(ImGui.CalcTextSize(left).X, ImGui.CalcTextSize(rightIcon).X) + style.FramePadding.X * 2f;
        ImGui.PopFont();
        var text = $"{page + 1}/{pageCount}";
        var width = iconButton * 2f + ImGui.CalcTextSize(text).X + style.ItemSpacing.X * 2f;

        ImGui.SameLine();
        if (ContentRight() - ImGui.GetCursorPosX() < width)
            ImGui.NewLine();
        var x = ContentRight() - width;
        if (x > ImGui.GetCursorPosX())
            ImGui.SetCursorPosX(x);

        ImGui.PushID(id);
        ImGui.PushFont(UiBuilder.IconFont);
        ImGui.BeginDisabled(page == 0);
        if (ImGui.Button($"{left}##prev", new Vector2(iconButton, 0f)))
            page--;
        ImGui.EndDisabled();
        ImGui.PopFont();
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled(text);
        ImGui.SameLine();
        ImGui.PushFont(UiBuilder.IconFont);
        ImGui.BeginDisabled(page >= pageCount - 1);
        if (ImGui.Button($"{rightIcon}##next", new Vector2(iconButton, 0f)))
            page++;
        ImGui.EndDisabled();
        ImGui.PopFont();
        ImGui.PopID();
    }

    /// <summary>
    /// Clickable card title: gold chevron + title that expands/collapses the card body. Leaves
    /// <paramref name="reserveRight"/> free at the right for a pinned pill. Returns true when toggled.
    /// </summary>
    internal static bool CardToggleHeader(string id, string title, ref bool expanded, float reserveRight = 0f)
    {
        var s = Scale;
        var height = ImGui.GetTextLineHeight();
        var width = Math.Max(1f, ContentRight() - ImGui.GetCursorPosX() - reserveRight);
        var p = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, new Vector2(width, height));
        if (clicked)
            expanded = !expanded;

        var dl = ImGui.GetWindowDrawList();
        var color = ImGui.GetColorU32(ImGui.IsItemHovered() ? Theme.Text : Theme.Gold);
        ImGui.PushFont(UiBuilder.IconFont);
        var chevron = (expanded ? FontAwesomeIcon.ChevronDown : FontAwesomeIcon.ChevronRight).ToIconString();
        var chevronSize = ImGui.CalcTextSize(chevron);
        dl.AddText(new Vector2(p.X, p.Y + (height - chevronSize.Y) * 0.5f), color, chevron);
        ImGui.PopFont();
        dl.AddText(new Vector2(p.X + chevronSize.X + 6f * s, p.Y), color, title);
        if (ImGui.IsItemFocused() && ImGui.GetIO().NavVisible)
            dl.AddRect(p - new Vector2(2f * s), p + new Vector2(width, height) + new Vector2(2f * s),
                ImGui.GetColorU32(Theme.Gold), 3f * s);
        return clicked;
    }

    /// <summary>
    /// One-line text that ends at <paramref name="rightEdge"/> (window-local X; defaults to the content edge).
    /// Text that doesn't fit is cut with "…" and shows in full on hover. The hover is not help text, so it
    /// ignores the "Show UI tooltips" setting.
    /// </summary>
    internal static void TruncatedText(string text, float? rightEdge = null, Vector4? color = null)
    {
        var available = Math.Max(0f, (rightEdge ?? ContentRight()) - ImGui.GetCursorPosX());
        var display = text;
        var truncated = ImGui.CalcTextSize(text).X > available;
        if (truncated)
        {
            const string ellipsis = "…";
            var room = available - ImGui.CalcTextSize(ellipsis).X;
            int lo = 0, hi = text.Length;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (ImGui.CalcTextSize(text[..mid]).X <= room) lo = mid;
                else hi = mid - 1;
            }
            if (lo > 0 && char.IsHighSurrogate(text[lo - 1])) lo--;
            display = text[..lo].TrimEnd() + ellipsis;
        }

        if (color is { } c) ImGui.PushStyleColor(ImGuiCol.Text, c);
        ImGui.TextUnformatted(display);
        if (color is not null) ImGui.PopStyleColor();
        if (truncated && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            InfoTooltip(text);
    }

    /// <summary>
    /// Always-on wrapped tooltip for information (full text, item name and ID), not help text;
    /// help text goes through <c>TooltipHelper.Show</c> so it follows "Show UI tooltips".
    /// </summary>
    internal static void InfoTooltip(string text)
    {
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 35f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }

    // Text of the number field being edited; ImGui only lets one item be active at a time.
    private static uint _numberEditId;
    private static string _numberEditBuffer = string.Empty;

    /// <summary>
    /// Integer field shown with thousands separators (e.g. 10,000). While editing, only digits are read,
    /// so "10,000" or "10 000" can be typed or pasted. The value is clamped to
    /// <paramref name="min"/>–<paramref name="max"/> and applied as you type and again when the field
    /// is left. Returns true when <paramref name="value"/> changed.
    /// </summary>
    internal static bool InputNumber(string label, ref int value, int min, int max)
    {
        var id = ImGui.GetID(label);
        var editing = _numberEditId == id;
        var buffer = editing ? _numberEditBuffer : value.ToString("N0", CultureInfo.CurrentCulture);
        var edited = ImGui.InputText(label, ref buffer, 16, ImGuiInputTextFlags.AutoSelectAll);
        var active = ImGui.IsItemActive();
        var source = edited ? buffer : editing && !active ? _numberEditBuffer : null;
        if (active)
        {
            _numberEditId = id;
            _numberEditBuffer = buffer;
        }
        else if (editing)
        {
            _numberEditId = 0;
            _numberEditBuffer = string.Empty;
        }

        if (source is null)
            return false;
        var digits = new string(source.Where(char.IsAsciiDigit).ToArray());
        long parsed = digits.Length == 0 ? min : long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : max;
        var clamped = (int)Math.Clamp(parsed, min, max);
        if (clamped == value)
            return false;
        value = clamped;
        return true;
    }

    /// <summary>Muted variant of <see cref="TruncatedText"/>, matching <c>ImGui.TextDisabled</c>.</summary>
    internal static void TruncatedTextDisabled(string text, float? rightEdge = null)
        => TruncatedText(text, rightEdge, ImGui.GetStyle().Colors[(int)ImGuiCol.TextDisabled]);

    /// <summary>Text right-aligned in the current table cell (for gil and quantity columns).</summary>
    internal static void RightAlignedCellText(string text)
    {
        var x = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(text).X;
        if (x > ImGui.GetCursorPosX())
            ImGui.SetCursorPosX(x);
        ImGui.TextUnformatted(text);
    }

    /// <summary>NQ / HQ pills for a quality-membership cell, or a muted dash when neither is set.</summary>
    internal static void QualityPills(bool nq, bool hq, Vector4 color)
    {
        if (!nq && !hq)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextDisabled("—");
            return;
        }

        if (nq)
            Pill("NQ", color);
        if (hq)
        {
            if (nq)
                ImGui.SameLine(0f, ImGui.GetStyle().ItemInnerSpacing.X);
            Pill("HQ", color);
        }
    }

    // ---------------------------------------------------------------- headers

    /// <summary>Gold icon + title line, used for card titles and in-popup section headers.</summary>
    internal static void HeaderLine(FontAwesomeIcon? icon, string title)
    {
        var gold = Theme.Gold;
        if (icon is { } glyph)
        {
            ImGui.PushFont(UiBuilder.IconFont);
            ImGui.TextColored(gold, glyph.ToIconString());
            ImGui.PopFont();
            ImGui.SameLine(0f, 6f * Scale);
        }
        ImGui.TextColored(gold, title);
    }

    /// <summary>Section header with a thin gold rule, for groups that are not wrapped in a card.</summary>
    internal static void SectionHeader(
        FontAwesomeIcon? icon,
        string title,
        string? pill = null,
        Vector4? pillColor = null,
        string? pillTooltip = null,
        Configuration? config = null)
    {
        HeaderLine(icon, title);
        if (pill is not null)
            RightAlignedPill(pill, pillColor, frameAligned: false, pillTooltip, config);
        var dl = ImGui.GetWindowDrawList();
        var p = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var y = p.Y - ImGui.GetStyle().ItemSpacing.Y * 0.5f;
        dl.AddLine(new Vector2(p.X, y), new Vector2(p.X + width, y),
            ImGui.GetColorU32(Theme.Gold with { W = 0.35f }), Math.Max(1f, Scale));
        ImGui.Dummy(new Vector2(1f, 1f * Scale));
    }

    // ---------------------------------------------------------------- table headers

    /// <summary>Start a hand-drawn header row filled with the theme's header band. Follow with <see cref="HeaderCell"/>.</summary>
    internal static void BeginHeaderRow()
    {
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(Theme.HeaderBand));
    }

    /// <summary>
    /// Draw a muted header label in column <paramref name="column"/>, centred or left-aligned, with a faint
    /// gold line along the bottom of the cell. Adjacent cells join into one divider.
    /// </summary>
    internal static void HeaderCell(int column, string label, bool center)
    {
        if (!ImGui.TableSetColumnIndex(column))
            return;

        var cellTop = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        if (label.Length > 0)
        {
            if (center)
            {
                var textWidth = ImGui.CalcTextSize(label).X;
                ImGui.SetCursorPosX(ImGui.GetCursorPosX() + Math.Max(0f, (width - textWidth) * 0.5f));
            }
            ImGui.TextColored(Theme.HeaderLabel, label);
        }
        else
        {
            ImGui.Dummy(new Vector2(1f, ImGui.GetTextLineHeight()));
        }

        DrawHeaderDivider(cellTop, width);
    }

    /// <summary>
    /// Replacement for <c>ImGui.TableHeadersRow()</c>: same per-column <c>TableHeader</c> calls (sorting and
    /// resizing unchanged) with muted labels, the header band and the gold divider.
    /// </summary>
    internal static void HeadersRow()
    {
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, ImGui.GetColorU32(Theme.HeaderBand));
        var columns = ImGui.TableGetColumnCount();
        ImGui.PushStyleColor(ImGuiCol.Text, Theme.HeaderLabel);
        for (var i = 0; i < columns; i++)
        {
            if (!ImGui.TableSetColumnIndex(i))
                continue;

            var cellTop = ImGui.GetCursorScreenPos();
            var width = ImGui.GetContentRegionAvail().X;
            ImGui.PushID(i);
            ImGui.TableHeader(ImGui.TableGetColumnName(i));
            ImGui.PopID();
            DrawHeaderDivider(cellTop, width);
        }
        ImGui.PopStyleColor();
    }

    private static void DrawHeaderDivider(Vector2 cellTop, float contentWidth)
    {
        var pad = ImGui.GetStyle().CellPadding;
        var y = MathF.Floor(cellTop.Y + ImGui.GetTextLineHeight() + pad.Y) - 1f;
        ImGui.GetWindowDrawList().AddLine(
            new Vector2(cellTop.X - pad.X, y),
            new Vector2(cellTop.X + contentWidth + pad.X, y),
            ImGui.GetColorU32(Theme.HeaderDivider),
            Math.Max(1f, MathF.Round(Scale)));
    }

    // ---------------------------------------------------------------- pills

    /// <summary>Small read-only badge. Not a click target; hover shows <paramref name="tooltip"/>.</summary>
    internal static void Pill(string text, Vector4? color = null, string? tooltip = null, Configuration? config = null)
    {
        var size = PillSize(text);
        var p = ImGui.GetCursorScreenPos();
        // Centre the pill on the current line's frame height when following a frame widget.
        var offset = MathF.Max(0f, (ImGui.GetFrameHeight() - size.Y) * 0.5f);
        p.Y += offset;
        ImGui.Dummy(new Vector2(size.X, ImGui.GetFrameHeight()));
        DrawPill(ImGui.GetWindowDrawList(), p, text, color ?? Theme.Jade);
        ShowPillTooltip(tooltip, config);
    }

    /// <summary>Read-only pill aligned to a text line (for use beside labels rather than frame widgets).</summary>
    internal static void InlinePill(string text, Vector4? color = null, string? tooltip = null, Configuration? config = null)
    {
        var size = PillSize(text);
        var p = ImGui.GetCursorScreenPos();
        p.Y += MathF.Round((ImGui.GetTextLineHeight() - size.Y) * 0.5f);
        ImGui.Dummy(new Vector2(size.X, ImGui.GetTextLineHeight()));
        DrawPill(ImGui.GetWindowDrawList(), p, text, color ?? Theme.Jade);
        ShowPillTooltip(tooltip, config);
    }

    /// <summary>
    /// Pill on the current line, pinned to the window's right content edge so a column of them lines up.
    /// <paramref name="frameAligned"/> centres it on a frame widget's height (switches) instead of a text line.
    /// </summary>
    internal static void RightAlignedPill(
        string text,
        Vector4? color,
        bool frameAligned,
        string? tooltip = null,
        Configuration? config = null)
    {
        ImGui.SameLine();
        var x = ContentRight() - PillSize(text).X;
        if (x > ImGui.GetCursorPosX())
            ImGui.SetCursorPosX(x);
        if (frameAligned)
            Pill(text, color, tooltip, config);
        else
            InlinePill(text, color, tooltip, config);
    }

    /// <summary>Pill tooltips follow the Show UI tooltips setting when a configuration is supplied.</summary>
    private static void ShowPillTooltip(string? tooltip, Configuration? config)
    {
        if (tooltip is null || !ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            return;
        if (config is not null)
            Ui.TooltipHelper.Show(config, tooltip);
        else
            InfoTooltip(tooltip);
    }

    internal static Vector2 PillSize(string text)
    {
        var s = Scale;
        var textSize = ImGui.CalcTextSize(text);
        return new Vector2(textSize.X + 12f * s, textSize.Y + 2f * s);
    }

    /// <summary>Draw a pill at a screen position without adding an item (for use inside other widgets).</summary>
    internal static void DrawPill(ImDrawListPtr dl, Vector2 p, string text, Vector4 color)
    {
        var s = Scale;
        var size = PillSize(text);
        var radius = size.Y * 0.5f;
        dl.AddRectFilled(p, p + size, ImGui.GetColorU32(Tint(color, 0.18f)), radius);
        dl.AddRect(p, p + size, ImGui.GetColorU32(Tint(color, 0.55f)), radius);
        dl.AddText(p + new Vector2(6f * s, 1f * s), ImGui.GetColorU32(color), text);
    }

    // ---------------------------------------------------------------- switches

    /// <summary>
    /// Checkbox replacement drawn as an on/off switch with its label. One item, so
    /// <c>ImGui.IsItemHovered()</c> afterwards covers both the switch and label.
    /// Returns true when toggled, like <c>ImGui.Checkbox</c>.
    /// </summary>
    internal static bool Toggle(string label, ref bool value)
    {
        var s = Scale;
        var style = ImGui.GetStyle();
        var display = VisibleLabel(label);
        var frame = ImGui.GetFrameHeight();
        var trackH = MathF.Round(frame * 0.72f);
        var trackW = MathF.Round(trackH * 1.85f);
        var textSize = display.Length > 0 ? ImGui.CalcTextSize(display) : Vector2.Zero;
        var size = new Vector2(trackW + (display.Length > 0 ? style.ItemInnerSpacing.X + textSize.X : 0f), frame);

        var p = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(label, size);
        if (clicked)
            value = !value;

        var hovered = ImGui.IsItemHovered();
        var held = ImGui.IsItemActive();
        var dl = ImGui.GetWindowDrawList();
        var trackMin = p + new Vector2(0f, (frame - trackH) * 0.5f);
        var trackMax = trackMin + new Vector2(trackW, trackH);
        var on = value;
        var track = on
            ? Tint(Theme.Jade, hovered || held ? 0.95f : 0.78f)
            : (hovered || held ? Theme.TrackHover : Theme.Track);
        dl.AddRectFilled(trackMin, trackMax, ImGui.GetColorU32(track), trackH * 0.5f);
        if (ImGui.IsItemFocused() && ImGui.GetIO().NavVisible)
            dl.AddRect(trackMin - new Vector2(2f * s), trackMax + new Vector2(2f * s),
                ImGui.GetColorU32(Theme.Gold), trackH * 0.5f + 2f * s, ImDrawFlags.None, Math.Max(1f, s));

        var knobR = trackH * 0.5f - 2.5f * s;
        var knobX = on ? trackMax.X - trackH * 0.5f : trackMin.X + trackH * 0.5f;
        dl.AddCircleFilled(new Vector2(knobX, trackMin.Y + trackH * 0.5f), knobR,
            ImGui.GetColorU32(on ? Theme.Text : Theme.Dim));

        if (display.Length > 0)
        {
            dl.AddText(new Vector2(trackMax.X + style.ItemInnerSpacing.X, p.Y + (frame - textSize.Y) * 0.5f),
                ImGui.GetColorU32(ImGuiCol.Text), display);
        }

        return clicked;
    }

    // ---------------------------------------------------------------- segmented control

    /// <summary>Adjacent rounded buttons acting as a single choice. Returns true when the selection changed.</summary>
    internal static bool Segmented(string id, IReadOnlyList<string> labels, ref int selected)
    {
        var s = Scale;
        var style = ImGui.GetStyle();
        var changed = false;
        var height = ImGui.GetFrameHeight();
        var radius = 4f * s;
        ImGui.PushID(id);
        for (var i = 0; i < labels.Count; i++)
        {
            if (i > 0)
                ImGui.SameLine(0f, 0f);

            var text = labels[i];
            var width = ImGui.CalcTextSize(text).X + style.FramePadding.X * 2.6f;
            var p = ImGui.GetCursorScreenPos();
            if (ImGui.InvisibleButton($"##seg{i}", new Vector2(width, height)) && selected != i)
            {
                selected = i;
                changed = true;
            }

            var hovered = ImGui.IsItemHovered();
            var isSelected = selected == i;
            var dl = ImGui.GetWindowDrawList();
            var flags = labels.Count == 1
                ? ImDrawFlags.RoundCornersAll
                : i == 0 ? ImDrawFlags.RoundCornersLeft
                : i == labels.Count - 1 ? ImDrawFlags.RoundCornersRight
                : ImDrawFlags.RoundCornersNone;
            var bg = isSelected
                ? Tint(Theme.Gold, hovered ? 0.42f : 0.34f)
                : (hovered ? Theme.TrackHover : Theme.Control);
            var max = p + new Vector2(width, height);
            dl.AddRectFilled(p, max, ImGui.GetColorU32(bg), radius, flags);
            dl.AddRect(p, max, ImGui.GetColorU32(isSelected ? Theme.Gold : Theme.ControlBorder), radius, flags);
            if (ImGui.IsItemFocused() && ImGui.GetIO().NavVisible)
                dl.AddRect(p - new Vector2(1f * s), max + new Vector2(1f * s), ImGui.GetColorU32(Theme.Gold), radius, flags);
            var textSize = ImGui.CalcTextSize(text);
            dl.AddText(p + new Vector2((width - textSize.X) * 0.5f, (height - textSize.Y) * 0.5f),
                ImGui.GetColorU32(isSelected ? Theme.Text : Theme.Dim), text);
        }
        ImGui.PopID();
        return changed;
    }

    // ---------------------------------------------------------------- helpers

    internal static Vector4 Tint(Vector4 color, float amount)
        => RrTheme.Blend(Theme.Card, color, amount);

    private static string VisibleLabel(string label)
    {
        var hash = label.IndexOf("##", StringComparison.Ordinal);
        return hash < 0 ? label : label[..hash];
    }
}
