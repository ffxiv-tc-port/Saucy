using Dalamud.Bindings.ImGui;
namespace Saucy.Framework;

/// <summary>畫世界座標標記用的全畫面透明疊加窗。只在 Draw（ImGui）呼叫。</summary>
internal static class WorldOverlay
{
    private const ImGuiWindowFlags ViewportOverlayFlags =
        ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoTitleBar |
        ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoInputs |
        ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus;

    /// <summary>蓋滿主視窗、不吃輸入也不搶焦點；一律 <c>using</c>，<see cref="ImGuiScopes.WindowScope.Success"/> 為 false 就不要畫。</summary>
    public static ImGuiScopes.WindowScope BeginViewport(string name)
    {
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.Pos);
        ImGui.SetNextWindowSize(viewport.Size);
        return ImGuiScopes.Window(name, ViewportOverlayFlags);
    }
}
