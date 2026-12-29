using Dalamud.Bindings.ImGui;

namespace RetainerRepricer.Ui;

internal static class TooltipHelper
{
    public static void Show(Configuration? config, string? text)
    {
        if (config?.ShowTooltips != true)
            return;

        if (string.IsNullOrWhiteSpace(text))
            return;

        // Wrap long sentences at a readable width; explicit line breaks still start new lines.
        ImGui.BeginTooltip();
        ImGui.PushTextWrapPos(ImGui.GetFontSize() * 35f);
        ImGui.TextUnformatted(text);
        ImGui.PopTextWrapPos();
        ImGui.EndTooltip();
    }
}
