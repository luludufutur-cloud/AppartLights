using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace AppartLights;

// The settings of the light being added / edited live in their own window, so the main window stays a simple list.
public sealed class LightEditorWindow : Window
{
    private readonly MainWindow main;

    public LightEditorWindow(MainWindow main) : base("Edit light##AppartLightsEdit")
    {
        this.main = main;
        Size = new Vector2(560f, 660f);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(440f, 320f), MaximumSize = new Vector2(1400f, 1400f) };
    }

    public override bool DrawConditions() => !Plugin.GameGui.GameUiHidden;

    public override void Draw() => main.DrawEditorContent();

    // The X of the window = Done.
    public override void OnClose() => main.EndEditFromWindow();
}
