using Sandbox;
using Sandbox.Graphics.GUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using ClientPlugin.Render;
using VRage.Game;
using VRage.Utils;
using VRageMath;

namespace ClientPlugin.Settings;

// Vulkan renderer settings (user layout, 2026-10-30):
//   title
//   tab 1 | tab 2 | ... | Info
//   scrolling options section
//   details section (filled from the option under the mouse)
//   Auto configure | Save | Cancel
//   Plugin by SentorX
// Options apply live while the screen is open (so their effect can be seen); Save writes them to disk, Cancel and
// Escape restore the values from when the screen was opened.
internal class SettingsScreen : MyGuiScreenBase
{
    private const string InfoTab = "Info";
    private static readonly Vector2 ScreenSize = new Vector2(0.62f, 0.9f);
    private const float Padding = 0.012f;
    private const float RowPadding = 0.008f;

    private readonly SettingsGenerator generator;
    private readonly Dictionary<PropertyInfo, object> snapshot;
    private readonly List<string> tabs;
    private string activeTab;
    private bool saved;

    private List<SettingsRow> rows = new();
    private readonly List<MyGuiControlButton> tabButtons = new();
    private MyGuiControlParent optionsParent;
    private MyGuiControlScrollablePanel optionsPanel;
    private MyGuiControlMultilineText infoText;
    private MyGuiControlMultilineText details;
    private SettingsRow hoveredRow;

    public override string GetFriendlyName() => "VulkanRendererSettings";

    public SettingsScreen(SettingsGenerator generator) : base(
        new Vector2(0.5f, 0.5f),
        MyGuiConstants.SCREEN_BACKGROUND_COLOR,
        ScreenSize,
        false,
        null,
        MySandboxGame.Config.UIBkOpacity,
        MySandboxGame.Config.UIOpacity)
    {
        this.generator = generator;
        snapshot = generator.Snapshot();
        tabs = generator.Tabs;
        tabs.Add(InfoTab);
        activeTab = tabs[0];

        EnabledBackgroundFade = true;
        m_closeOnEsc = true;
        m_drawEvenWithoutFocus = true;
        CanHideOthers = true;
        CanBeHidden = true;
        CloseButtonEnabled = true;
    }

    public override void LoadContent()
    {
        base.LoadContent();
        RecreateControls(true);
    }

    public override void RecreateControls(bool constructor)
    {
        base.RecreateControls(constructor);
        var top = -ScreenSize.Y * 0.5f;
        var width = ScreenSize.X - 2f * Padding;

        // Title
        AddCaption(generator.Name, captionScale: 1f);

        // Tabs
        tabButtons.Clear();
        var tabWidth = (width - (tabs.Count - 1) * 0.004f) / tabs.Count;
        var tabY = top + 0.095f;
        for (var i = 0; i < tabs.Count; i++)
        {
            var tab = tabs[i];
            var button = new MyGuiControlButton(
                position: new Vector2(-0.5f * width + i * (tabWidth + 0.004f), tabY),
                visualStyle: MyGuiControlButtonStyleEnum.Rectangular,
                size: new Vector2(tabWidth, 0.035f),
                originAlign: MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP,
                text: new StringBuilder(tab),
                textScale: 0.75f,
                onButtonClick: _ => SelectTab(tab));
            button.CanHaveFocus = false; // keyboard focus would highlight the first tab like an active one
            tabButtons.Add(button);
            Controls.Add(button);
        }

        // Options (scrolling) and the Info text share this area.
        var optionsTop = tabY + 0.05f;
        var optionsHeight = 0.5f;
        optionsParent = new MyGuiControlParent
        {
            OriginAlign = MyGuiDrawAlignEnum.HORISONTAL_CENTER_AND_VERTICAL_TOP,
            Position = Vector2.Zero,
            Size = new Vector2(width, optionsHeight),
        };
        optionsPanel = new MyGuiControlScrollablePanel(optionsParent)
        {
            BackgroundTexture = null,
            BorderHighlightEnabled = false,
            BorderEnabled = true,
            OriginAlign = MyGuiDrawAlignEnum.HORISONTAL_CENTER_AND_VERTICAL_TOP,
            Position = new Vector2(0f, optionsTop),
            Size = new Vector2(width, optionsHeight),
            ScrollbarVEnabled = true,
            CanFocusChildren = true,
            ScrolledAreaPadding = new MyGuiBorderThickness(0.005f),
            DrawScrollBarSeparator = true,
        };
        Controls.Add(optionsPanel);

        // Multiline text boxes are positioned by their centre (a top origin set after construction is not used for
        // the text itself).
        infoText = new MyGuiControlMultilineText(
            position: new Vector2(0f, optionsTop + 0.5f * optionsHeight),
            size: new Vector2(width, optionsHeight),
            textAlign: MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP,
            textBoxAlign: MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP,
            drawScrollbarV: true,
            drawScrollbarH: false,
            textScale: 0.75f,
            textPadding: new MyGuiBorderThickness(0.008f))
        {
            Text = new StringBuilder(BuildInfoText()),
            BorderEnabled = true,
        };
        Controls.Add(infoText);

        // Details (hover)
        var detailsTop = optionsTop + optionsHeight + 0.015f;
        details = new MyGuiControlMultilineText(
            position: new Vector2(0f, detailsTop + 0.055f),
            size: new Vector2(width, 0.11f),
            textAlign: MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP,
            textBoxAlign: MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_TOP,
            drawScrollbarV: false,
            drawScrollbarH: false,
            textScale: 0.75f,
            textPadding: new MyGuiBorderThickness(0.008f))
        {
            BorderEnabled = true,
        };
        Controls.Add(details);

        // Buttons
        var buttonsY = detailsTop + 0.11f + 0.035f;
        var buttonWidth = (width - 2f * 0.01f) / 3f;
        Controls.Add(MakeButton("Auto configure", -0.5f * width, buttonsY, buttonWidth,
            "Choose quality settings for the detected GPU (type and video memory). Lighting tuning is not changed. " +
            "Options marked 'restart required' apply on the next start.", OnAutoConfigure));
        Controls.Add(MakeButton("Save", -0.5f * width + buttonWidth + 0.01f, buttonsY, buttonWidth,
            "Keep the changes and close.", _ => { Save(); CloseScreen(); }));
        Controls.Add(MakeButton("Cancel", -0.5f * width + 2f * (buttonWidth + 0.01f), buttonsY, buttonWidth,
            "Undo the changes made since this screen was opened and close.", _ => CloseScreen()));

        // Credits
        Controls.Add(new MyGuiControlLabel(
            position: new Vector2(0f, ScreenSize.Y * 0.5f - 0.03f),
            text: "Plugin by SentorX",
            textScale: 0.7f,
            originAlign: MyGuiDrawAlignEnum.HORISONTAL_CENTER_AND_VERTICAL_CENTER)
        {
            ColorMask = new Vector4(0.7f, 0.75f, 0.8f, 1f),
        });

        SelectTab(activeTab);
    }

    private MyGuiControlButton MakeButton(string text, float x, float y, float width, string tooltip,
        Action<MyGuiControlButton> onClick)
    {
        return new MyGuiControlButton(
            position: new Vector2(x, y),
            visualStyle: MyGuiControlButtonStyleEnum.Rectangular,
            size: new Vector2(width, 0.04f),
            originAlign: MyGuiDrawAlignEnum.HORISONTAL_LEFT_AND_VERTICAL_CENTER,
            toolTip: tooltip,
            text: new StringBuilder(text),
            textScale: 0.8f,
            onButtonClick: onClick);
    }

    // Test hook (VULKAN_TEST_SETTINGS): open on a tab by name.
    public void ShowTab(string tab)
    {
        var match = tabs.FirstOrDefault(t => string.Equals(t, tab, StringComparison.OrdinalIgnoreCase));
        if (match != null && tabButtons.Count > 0)
            SelectTab(match);
        else if (match != null)
            activeTab = match;
    }

    private void SelectTab(string tab)
    {
        activeTab = tab;
        // The active tab keeps the button's highlight (stock FORCED highlight); the others highlight on hover.
        for (var i = 0; i < tabButtons.Count; i++)
        {
            var active = tabs[i] == tab;
            tabButtons[i].Selected = active; // FORCED highlights while Selected
            tabButtons[i].HighlightType = active ? MyGuiControlHighlightType.FORCED : MyGuiControlHighlightType.WHEN_CURSOR_OVER;
        }

        var info = tab == InfoTab;
        infoText.Visible = info;
        optionsPanel.Visible = !info;
        hoveredRow = null;
        SetDetails(info
            ? "Information about the Vulkan renderer: what it does, how to use it, and diagnostic switches."
            : "Point at an option to see what it does.");
        if (!info)
            RebuildOptions();
    }

    private void RebuildOptions()
    {
        optionsParent.Controls.Clear();
        rows = generator.CreateRows().Where(r => r.Info.Tab == activeTab).ToList();
        foreach (var row in rows)
        {
            foreach (var control in row.Controls)
                optionsParent.Controls.Add(control.GuiControl);
        }
        LayoutRows();
    }

    // Same row layout as Layouts/Simple: labels at a minimum width, fill factors share the rest.
    private void LayoutRows()
    {
        var totalWidth = optionsPanel.ScrolledAreaSize.X - 2f * RowPadding;
        var totalHeight = RowPadding + rows.Sum(r => r.Controls.Max(c => c.GuiControl.Size.Y) + RowPadding);
        optionsParent.Size = new Vector2(optionsParent.Size.X, Math.Max(totalHeight, optionsPanel.Size.Y - 0.01f));

        var rowY = -0.5f * optionsParent.Size.Y + RowPadding;
        foreach (var row in rows)
        {
            var rowHeight = row.Controls.Max(c => c.GuiControl.Size.Y);
            var controlY = rowY + 0.5f * rowHeight;
            rowY += rowHeight + RowPadding;

            var totalMinWidth = row.Controls.Sum(c => (c.FixedWidth ?? c.MinWidth) + c.RightMargin);
            var remainingWidth = Math.Max(0f, totalWidth - totalMinWidth);
            var sumFillFactors = row.Controls.Sum(c => c.FixedWidth.HasValue ? 0f : c.FillFactor ?? 0f);
            var unitWidth = sumFillFactors > 0f ? remainingWidth / sumFillFactors : 0f;

            var controlX = -0.5f * optionsParent.Size.X + RowPadding;
            foreach (var control in row.Controls)
            {
                var guiControl = control.GuiControl;
                guiControl.Position = new Vector2(controlX, controlY) + control.Offset;
                guiControl.OriginAlign = control.OriginAlign;
                var sizeY = guiControl.Size.Y;
                if (control.FixedWidth.HasValue)
                {
                    guiControl.Size = new Vector2(control.FixedWidth.Value, sizeY);
                    guiControl.SetMaxWidth(control.FixedWidth.Value);
                }
                else if (control.FillFactor.HasValue)
                {
                    guiControl.Size = new Vector2(Math.Max(control.MinWidth, unitWidth * control.FillFactor.Value), sizeY);
                }
                else
                {
                    guiControl.Size = new Vector2(Math.Max(guiControl.Size.X, control.MinWidth), sizeY);
                }
                controlX += guiControl.Size.X + control.RightMargin;
            }
        }
        optionsPanel.RefreshInternals();
    }

    public override bool Update(bool hasFocus)
    {
        var result = base.Update(hasFocus);
        if (activeTab == InfoTab || rows.Count == 0)
            return result;

        // Details follow the option under the mouse; the last one stays shown.
        foreach (var row in rows)
        {
            if (row.Info.IsSeparator || !row.Controls.Any(c => c.GuiControl.IsMouseOver))
                continue;
            if (row != hoveredRow)
            {
                hoveredRow = row;
                SetDetails(row.Info.Description == null
                    ? row.Info.Label
                    : $"{row.Info.Label}\n{row.Info.Description}");
            }
            break;
        }
        return result;
    }

    private void SetDetails(string text)
    {
        details.Text = new StringBuilder(text);
    }

    private void OnAutoConfigure(MyGuiControlButton _)
    {
        var tier = AutoConfigure.Detect(out var reason);
        AutoConfigure.Apply(tier);
        if (activeTab != InfoTab)
            RebuildOptions(); // show the new values
        hoveredRow = null;
        SetDetails($"Auto configure: {tier} preset applied. {reason}\nPress Save to keep it. Options marked " +
                   "'restart required' apply on the next start.");
    }

    private void Save()
    {
        saved = true;
        ConfigStorage.Save(Config.Current);
    }

    public override void OnRemoved()
    {
        // Close button, Escape and Cancel discard the changes.
        if (!saved)
            SettingsGenerator.Restore(snapshot);
        base.OnRemoved();
    }

    private static string BuildInfoText()
    {
        var text = new StringBuilder();
        text.AppendLine("VULKAN RENDERER");
        text.AppendLine("Replaces the game's DirectX 11 renderer with a native Vulkan renderer: GPU-driven culling and drawing, " +
                        "cached sun shadows, occlusion culling, GPU-generated grass, temporal anti-aliasing and stock-matched " +
                        "lighting and post-processing.");
        text.AppendLine();
        text.AppendLine("THIS PC");
        text.AppendLine($"Renderer: {RendererStatus.ActiveRenderer}");
        text.AppendLine($"GPU: {RendererStatus.Gpu}");
        text.AppendLine($"Features: {RendererStatus.Features}");
        text.AppendLine();
        text.AppendLine("USING THE SETTINGS");
        text.AppendLine("- Options apply immediately while this screen is open so you can see their effect. Save keeps them; " +
                        "Cancel, Escape or the close button undo them.");
        text.AppendLine("- Options marked 'restart required' take effect after restarting the game.");
        text.AppendLine("- Auto configure picks quality settings for your GPU. Weaker or integrated GPUs get shadows, enhanced " +
                        "foliage and reflections reduced; strong GPUs get longer shadow/light distances and more detail.");
        text.AppendLine("- Tabs: General (renderer, frame limit, diagnostics), Quality (shadows, anti-aliasing, foliage, " +
                        "reflections, detail), Lighting (exposure and lighting tuning, weather), Testing (offline admin tools).");
        text.AppendLine();
        text.AppendLine("PERFORMANCE TIPS");
        text.AppendLine("- Shadow distance, light distance and model detail cost the most GPU time.");
        text.AppendLine("- TAA is cheaper than MSAA and also smooths grass and thin lines; it replaces MSAA while enabled.");
        text.AppendLine("- Grass distance and density are the game's own settings (Options > Graphics); very long grass " +
                        "distances are limited by the grass memory budget, which the log reports.");
        text.AppendLine("- The diagnostics overlay (General tab) shows frame time, GPU work and memory.");
        text.AppendLine();
        text.AppendLine("TROUBLESHOOTING");
        text.AppendLine("- If Vulkan cannot start, the game falls back to DirectX 11 automatically; the reason is shown under " +
                        "General > Active renderer.");
        text.AppendLine("- The Space Engineers log contains '[Vulkan]' lines with details for bug reports.");
        return text.ToString();
    }
}
