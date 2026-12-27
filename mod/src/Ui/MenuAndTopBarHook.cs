using System;
using Godot;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using SpireAdvisor;
using SpireAdvisor.Decisions;

namespace SpireStyleRecorder.Ui;

internal sealed class MenuAndTopBarHook : IDisposable
{
    private const string TopBarNodeName = "SpireStyleTopBarBtn";

    private readonly RecorderConfig _cfg;
    private readonly AnalyticsOverlay _overlay;

    private CanvasLayer? _menuLayer;
    private Control? _menuAnchor;
    private Button? _menuBtn;

    private NTopBar? _attachedBar;
    private MarginContainer? _topBarWrap;
    private Button? _topBarBtn;

    public MenuAndTopBarHook(RecorderConfig cfg, AnalyticsOverlay overlay, Node root)
    {
        _cfg = cfg;
        _overlay = overlay;
        BuildMainMenuButton(root);
    }

    private void BuildMainMenuButton(Node root)
    {
        try
        {
            _menuLayer = new CanvasLayer { Layer = 75, Name = "SpireStyleMenuEntry" };
            Control full = new Control
            {
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            full.SetAnchorsPreset(Control.LayoutPreset.FullRect);

            MarginContainer mc = new MarginContainer
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            mc.SetAnchorsPreset(Control.LayoutPreset.BottomRight);
            mc.GrowHorizontal = Control.GrowDirection.Begin;
            mc.GrowVertical = Control.GrowDirection.Begin;
            mc.AddThemeConstantOverride("margin_right", 36);
            mc.AddThemeConstantOverride("margin_bottom", 36);

            _menuBtn = new Button
            {
                Text = Labels.Chinese ? "◆ 战绩与风格分析" : "◆ Run & Style Analytics",
                CustomMinimumSize = new Vector2(Labels.Chinese ? 204 : 226, 44),
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };
            StyleBoxFlat normal = new StyleBoxFlat
            {
                BgColor = new Color(0.068f, 0.094f, 0.155f, 0.82f),
                BorderColor = new Color(0.95f, 0.80f, 0.44f, 0.46f),
                ShadowSize = 12,
                ShadowColor = new Color(0f, 0f, 0f, 0.42f),
                ShadowOffset = new Vector2(0f, 4f),
                AntiAliasing = true,
            };
            normal.SetBorderWidthAll(1);
            normal.SetCornerRadiusAll(12);
            normal.SetContentMarginAll(10);

            StyleBoxFlat hover = new StyleBoxFlat
            {
                BgColor = new Color(0.118f, 0.156f, 0.242f, 0.94f),
                BorderColor = new Color(1.00f, 0.90f, 0.62f, 0.88f),
                ShadowSize = 16,
                ShadowColor = new Color(0.95f, 0.80f, 0.44f, 0.20f),
                ShadowOffset = new Vector2(0f, 4f),
                AntiAliasing = true,
            };
            hover.SetBorderWidthAll(1);
            hover.SetCornerRadiusAll(12);
            hover.SetContentMarginAll(10);

            _menuBtn.AddThemeStyleboxOverride("normal", normal);
            _menuBtn.AddThemeStyleboxOverride("hover", hover);
            _menuBtn.AddThemeStyleboxOverride("pressed", hover);
            _menuBtn.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
            _menuBtn.AddThemeColorOverride("font_color", new Color(0.95f, 0.93f, 0.88f));
            _menuBtn.AddThemeColorOverride("font_hover_color", new Color(0.96f, 0.84f, 0.52f));
            _menuBtn.AddThemeFontSizeOverride("font_size", 15);
            Font? font = NameResolver.BoldFont ?? NameResolver.BodyFont;
            if (font != null)
            {
                _menuBtn.AddThemeFontOverride("font", font);
            }
            _menuBtn.Pressed += () => _overlay.Open(AnalyticsOverlay.TabKind.Overview);

            mc.AddChild(_menuBtn);
            full.AddChild(mc);
            _menuLayer.AddChild(full);
            root.AddChild(_menuLayer);
            _menuAnchor = full;
        }
        catch (Exception e)
        {
            Log.Warn("MainMenu entry setup failed: " + e.Message);
        }
    }

    public void Sync(bool inRun)
    {
        SyncMainMenu(inRun);
        SyncTopBar(inRun);
    }

    private void SyncMainMenu(bool inRun)
    {
        if (_menuAnchor == null || !GodotObject.IsInstanceValid(_menuAnchor))
        {
            return;
        }
        if (!_cfg.ShowMainMenuButton || inRun || _overlay.Visible)
        {
            _menuAnchor.Visible = false;
            return;
        }
        bool show = false;
        try
        {
            NMainMenu? mm = NGame.Instance?.MainMenu;
            if (mm != null && GodotObject.IsInstanceValid(mm) && mm.IsVisibleInTree())
            {
                bool subOpen = mm.SubmenuStack?.SubmenusOpen ?? false;
                bool overlayOpen = NOverlayStack.Instance?.Peek() != null;
                show = !subOpen && !overlayOpen;
            }
        }
        catch { }
        _menuAnchor.Visible = show;
    }

    private void SyncTopBar(bool inRun)
    {
        try
        {
            NTopBar? bar = (inRun && _cfg.ShowTopbarButton) ? NRun.Instance?.GlobalUi?.TopBar : null;
            if (bar == null || !GodotObject.IsInstanceValid(bar))
            {
                if (_topBarWrap != null && GodotObject.IsInstanceValid(_topBarWrap))
                {
                    _topBarWrap.Visible = false;
                }
                if (bar == null)
                {
                    _attachedBar = null;
                    _topBarWrap = null;
                }
                return;
            }

            if (_attachedBar != bar || _topBarWrap == null || !GodotObject.IsInstanceValid(_topBarWrap))
            {
                AttachTopBar(bar);
            }
            if (_topBarWrap != null && GodotObject.IsInstanceValid(_topBarWrap))
            {
                _topBarWrap.Visible = true;
            }
        }
        catch (Exception e)
        {
            Log.Warn("TopBar sync failed: " + e.Message);
        }
    }

    private void AttachTopBar(NTopBar bar)
    {
        _attachedBar = bar;
        _topBarWrap = null;

        Container? right = bar.RightContainer;
        if (right == null || !GodotObject.IsInstanceValid(right) || right.GetChildCount() == 0)
        {
            return;
        }

        Node? existing = right.GetNodeOrNull(TopBarNodeName);
        if (existing != null && GodotObject.IsInstanceValid(existing))
        {
            right.RemoveChild(existing);
            existing.QueueFree();
        }

        MarginContainer wrap = new MarginContainer
        {
            Name = TopBarNodeName,
            MouseFilter = Control.MouseFilterEnum.Pass,
            CustomMinimumSize = new Vector2(0, 80),
        };
        wrap.AddThemeConstantOverride("margin_left", 4);
        wrap.AddThemeConstantOverride("margin_right", 14);
        wrap.AddThemeConstantOverride("margin_top", 20);
        wrap.AddThemeConstantOverride("margin_bottom", 20);

        Button btn = new Button
        {
            Text = Labels.Chinese ? "◆ 战绩" : "◆ Stats",
            CustomMinimumSize = new Vector2(Labels.Chinese ? 82 : 94, 36),
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        StyleBoxFlat normal = new StyleBoxFlat
        {
            BgColor = new Color(0.068f, 0.094f, 0.155f, 0.80f),
            BorderColor = new Color(0.95f, 0.80f, 0.44f, 0.44f),
            AntiAliasing = true,
        };
        normal.SetBorderWidthAll(1);
        normal.SetCornerRadiusAll(10);
        normal.SetContentMarginAll(7);

        StyleBoxFlat hover = new StyleBoxFlat
        {
            BgColor = new Color(0.118f, 0.156f, 0.242f, 0.94f),
            BorderColor = new Color(1.00f, 0.90f, 0.62f, 0.88f),
            AntiAliasing = true,
        };
        hover.SetBorderWidthAll(1);
        hover.SetCornerRadiusAll(10);
        hover.SetContentMarginAll(7);

        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", hover);
        btn.AddThemeStyleboxOverride("pressed", hover);
        btn.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        btn.AddThemeColorOverride("font_color", new Color(0.95f, 0.93f, 0.88f));
        btn.AddThemeColorOverride("font_hover_color", new Color(0.96f, 0.84f, 0.52f));
        btn.AddThemeFontSizeOverride("font_size", 14);
        Font? font = NameResolver.BoldFont ?? NameResolver.BodyFont;
        if (font != null)
        {
            btn.AddThemeFontOverride("font", font);
        }
        btn.Pressed += () => _overlay.Toggle(inRun: true);
        wrap.AddChild(btn);

        int timerIdx = bar.Timer != null && GodotObject.IsInstanceValid(bar.Timer) && bar.Timer.GetParent() == right
            ? bar.Timer.GetIndex()
            : 0;
        right.AddChild(wrap);
        right.MoveChild(wrap, Math.Max(0, timerIdx));
        _topBarWrap = wrap;
        _topBarBtn = btn;
    }

    public void RefreshLabels()
    {
        try
        {
            if (_menuBtn != null && GodotObject.IsInstanceValid(_menuBtn))
            {
                _menuBtn.Text = Labels.Chinese ? "◆ 战绩与风格分析" : "◆ Run & Style Analytics";
                _menuBtn.CustomMinimumSize = new Vector2(Labels.Chinese ? 204 : 226, 44);
            }
            if (_topBarBtn != null && GodotObject.IsInstanceValid(_topBarBtn))
            {
                _topBarBtn.Text = Labels.Chinese ? "◆ 战绩" : "◆ Stats";
                _topBarBtn.CustomMinimumSize = new Vector2(Labels.Chinese ? 82 : 94, 36);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        try
        {
            if (_menuLayer != null && GodotObject.IsInstanceValid(_menuLayer))
            {
                _menuLayer.QueueFree();
            }
        }
        catch { }
        try
        {
            if (_topBarWrap != null && GodotObject.IsInstanceValid(_topBarWrap))
            {
                _topBarWrap.QueueFree();
            }
        }
        catch { }
    }
}
