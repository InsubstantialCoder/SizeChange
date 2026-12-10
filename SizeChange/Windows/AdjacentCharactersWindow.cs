using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace SizeChange.Windows;

public class AdjacentCharactersWindow : Window, IDisposable
{
    private Plugin plugin;
    
    public AdjacentCharactersWindow(Plugin plugin) : base("Nearby Characters")
    {
        SizeCondition = ImGuiCond.Always;

        this.plugin = plugin;
    }

    public void Dispose() { }

    public override void Draw()
    {
        (ulong, string)[] localAdjacentPlayerIds = plugin.AdjacentPlayerContentIds;
        foreach ((ulong id, string name) contentIdNameTuple in localAdjacentPlayerIds)
        {
            ImGui.Text(contentIdNameTuple.name);
        }
    }
}
