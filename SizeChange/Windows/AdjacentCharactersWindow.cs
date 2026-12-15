using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Dalamud.Interface.Utility;

namespace SizeChange.Windows;

public class AdjacentCharactersWindow : Window, IDisposable
{
    private Plugin plugin;

    public AdjacentCharactersWindow(Plugin plugin) : base("Nearby Characters")
    {
        this.Size = new Vector2(300, 500);
        this.SizeCondition = ImGuiCond.Once;

        this.plugin = plugin;
    }

    public void Dispose() { }

    public override void Draw()
    {
        (ulong, string, bool)[] localAdjacentPlayerIds = plugin.AdjacentPlayerContentIds;
        foreach ((ulong id, string name, bool syncing) contentIdNameTuple in localAdjacentPlayerIds)
        {
            if (contentIdNameTuple.id == 0)
            {
                continue;
            }
            if(contentIdNameTuple.syncing)
            {
                var style = ImGui.GetStyle();
                float buttonsWidth = style.ItemSpacing.X + ImGuiHelpers.GetButtonSize("Block").X;
                float buttonOffset = ImGui.GetContentRegionAvail().X - buttonsWidth - style.ItemSpacing.X;

                ImGui.AlignTextToFramePadding();
                ImGui.PushStyleColor(ImGuiCol.Text, 0xff00ffff);
                if (ImGui.Selectable($"{contentIdNameTuple.name}", false, ImGuiSelectableFlags.None, new Vector2(buttonOffset, 0))) 
                { 
                    plugin.TargetPlayer(contentIdNameTuple.id);
                }
                ImGui.PopStyleColor();
                ImGui.SameLine();
                if(plugin.PlayerIsBlocked(contentIdNameTuple.id))
                {
                    if (ImGui.Button($"Allow##{contentIdNameTuple.id}"))
                    {
                        plugin.UnblockPlayer(contentIdNameTuple.id);
                    }
                }
                else
                {
                    if (ImGui.Button($"Pause##{contentIdNameTuple.id}"))
                    {
                        plugin.BlockPlayer(contentIdNameTuple.id);
                    }
                }
            }
        }

        foreach ((ulong id, string name, bool syncing) contentIdNameTuple in localAdjacentPlayerIds)
        {
            if (contentIdNameTuple.id == 0)
            {
                continue;
            }
            if(!contentIdNameTuple.syncing)
            {
                ImGui.TextColored(0xb0ffffff, contentIdNameTuple.name);
            }
        }
    }
}
