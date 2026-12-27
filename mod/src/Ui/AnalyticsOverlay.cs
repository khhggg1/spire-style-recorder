using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Platform;
using SpireAdvisor;
using SpireAdvisor.Decisions;
using SpireStyleRecorder.Stats;

namespace SpireStyleRecorder.Ui;

internal sealed class AnalyticsOverlay : IDisposable
{
    public enum TabKind
    {
        CurrentRun = 0,
        Overview = 1,
        CardPicks = 2,
        Playstyle = 3,
        History = 4,
    }

    private readonly RecorderConfig _cfg;
    private readonly string _styleDataDir;
    private readonly string _vocabJsonPath;
    private readonly string? _sts2AppDataDir;
    private readonly ulong _localSteamId;

    private CanvasLayer? _layer;
    private Control? _rootControl;
    private PanelContainer? _modalPanel;
    private Label? _brandTitleLabel;
    private Label? _brandSubLabel;
    private Label? _statusLabel;
    private Button? _vanillaBtn;
    private Button? _modeBtn;
    private Button? _outcomeBtn;
    private Button? _settingsBtn;
    private Control? _settingsPopover;
    private Button? _telemetryBtn;
    private Button? _langBtn;
    private Button? _refreshBtn;
    private Control? _consentOverlay;
    private VBoxContainer? _consentVBox;
    private PanelContainer? _cardPreviewPanel;
    private TextureRect? _cardPreviewTex;
    private Label? _cardPreviewTitle;
    private Label? _cardPreviewSub;
    private readonly Button[] _tabButtons = new Button[5];
    private VBoxContainer? _contentBox;
    private Tween? _openTween;
    private readonly ChartAnimationScope _chartAnim = new();

    public event Action? OnLanguageChanged;

    private TabKind _activeTab = TabKind.Overview;
    private readonly AnalyticsFilter _filter = new();
    private string _cardPicksCharacter = "ALL";
    private string _playstyleCharacter = "ALL";
    private string _historyCharacter = "ALL";
    private int _cardScopeMode; // 0: split, 1: class only, 2: other only
    private List<WhoCarriedSummary>? _cachedRuns;
    private WhoCarriedSummary? _liveSummary;
    private WhoCarriedSummary? _selectedRun;
    private bool _isLoading;
    private bool _dirty = true;

    // Plan A (v2.3.0): Airy Midnight-Indigo & Champagne-Gold Frosted-Glass Palette (delegates to UiTheme)
    private static readonly Color BgDim = UiTheme.BgDimTint;
    private static readonly Color ModalBg = UiTheme.ModalBg;
    private static readonly Color HeaderBg = UiTheme.HeaderBg;
    private static readonly Color TabStripBg = UiTheme.TabStripBg;
    private static readonly Color CardBg = UiTheme.CardBg;
    private static readonly Color CardBgElevated = UiTheme.CardBgElevated;
    private static readonly Color RowAltBg = UiTheme.RowAltBg;
    private static readonly Color TrackBg = UiTheme.TrackBg;

    private static readonly Color GoldPrimary = UiTheme.GoldPrimary;
    private static readonly Color GoldBright = UiTheme.GoldBright;
    private static readonly Color GoldBorder = UiTheme.GoldBorder;
    private static readonly Color SubtleBorder = UiTheme.BorderHairline;

    private static readonly Color TextLight = UiTheme.TextLight;
    private static readonly Color TextSub = UiTheme.TextSub;
    private static readonly Color TextMuted = UiTheme.TextMuted;

    private static readonly Color WinGreen = UiTheme.MintGreen;
    private static readonly Color LossRed = UiTheme.RoseRed;
    private static readonly Color AccentBlue = UiTheme.SkyCyan;
    private static readonly Color AccentPurple = UiTheme.SoftViolet;
    private static readonly Color AccentAmber = UiTheme.WarmAmber;

    private static readonly StyleBoxEmpty EmptyFocusBox = UiTheme.EmptyFocusBox;

    public bool Visible => _rootControl != null && GodotObject.IsInstanceValid(_rootControl) && _rootControl.Visible;

    public AnalyticsOverlay(RecorderConfig cfg, string styleDataDir, string vocabJsonPath, Node root)
    {
        _cfg = cfg;
        _styleDataDir = styleDataDir;
        _vocabJsonPath = vocabJsonPath;
        _filter.VanillaOnly = cfg.DefaultVanillaOnly;

        string appData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
        string cand = Path.Combine(appData, "SlayTheSpire2");
        _sts2AppDataDir = Directory.Exists(cand) ? cand : null;

        try { _localSteamId = PlatformUtil.GetLocalPlayerId(PlatformUtil.PrimaryPlatform); }
        catch { _localSteamId = 0; }

        BuildUi(root);
    }

    public void SetLiveSummary(WhoCarriedSummary? summary)
    {
        _liveSummary = summary;
        if (Visible && _activeTab == TabKind.CurrentRun && _selectedRun == null)
        {
            Render(animateCharts: false);
        }
    }

    public void MarkDirty()
    {
        _dirty = true;
    }

    public void Open(TabKind tab, WhoCarriedSummary? inspectedRun = null)
    {
        if (_rootControl == null || !GodotObject.IsInstanceValid(_rootControl))
        {
            return;
        }
        _activeTab = tab;
        if (inspectedRun != null)
        {
            _selectedRun = inspectedRun;
        }
        UpdateResponsiveModalSize();
        HideSettingsPopover();
        _rootControl.Visible = true;
        if (_dirty || _cachedRuns == null)
        {
            TriggerAsyncReload();
        }
        if (_consentOverlay != null && GodotObject.IsInstanceValid(_consentOverlay))
        {
            _consentOverlay.Visible = !_cfg.TelemetryPrompted && !string.IsNullOrWhiteSpace(_cfg.TelemetryEndpoint);
        }
        Render();
        PlayOpenAnimation();
    }

    public void Close()
    {
        HideSettingsPopover();
        HideCardPreview();
        _chartAnim.Reset();
        if (_openTween != null && GodotObject.IsInstanceValid(_openTween))
        {
            _openTween.Kill();
            _openTween = null;
        }
        if (_consentOverlay != null && GodotObject.IsInstanceValid(_consentOverlay))
        {
            _consentOverlay.Visible = false;
        }
        if (_rootControl != null && GodotObject.IsInstanceValid(_rootControl))
        {
            _rootControl.Visible = false;
        }
    }

    private void PlayOpenAnimation()
    {
        if (_modalPanel == null || !GodotObject.IsInstanceValid(_modalPanel) || _rootControl == null)
        {
            return;
        }
        try
        {
            if (_openTween != null && GodotObject.IsInstanceValid(_openTween))
            {
                _openTween.Kill();
            }
            _modalPanel.PivotOffset = _modalPanel.CustomMinimumSize * 0.5f;
            _modalPanel.Scale = new Vector2(0.965f, 0.965f);
            _modalPanel.Modulate = new Color(1f, 1f, 1f, 0.0f);
            _openTween = _rootControl.CreateTween();
            _openTween.SetParallel(true);
            _openTween.SetTrans(Tween.TransitionType.Cubic).SetEase(Tween.EaseType.Out);
            _openTween.TweenProperty(_modalPanel, "scale", Vector2.One, 0.18);
            _openTween.TweenProperty(_modalPanel, "modulate:a", 1.0f, 0.18);
        }
        catch { }
    }

    private void HideSettingsPopover()
    {
        if (_settingsPopover != null && GodotObject.IsInstanceValid(_settingsPopover))
        {
            _settingsPopover.Visible = false;
        }
    }

    private void HideCardPreview()
    {
        if (_cardPreviewPanel != null && GodotObject.IsInstanceValid(_cardPreviewPanel))
        {
            _cardPreviewPanel.Visible = false;
        }
    }

    private void AttachCardHover(Control target, string cardId, string subText)
    {
        target.MouseFilter = Control.MouseFilterEnum.Pass;
        string capturedId = cardId;
        string capturedSub = subText;
        target.MouseEntered += () => ShowCardPreview(capturedId, capturedSub, target);
        target.MouseExited += HideCardPreview;
    }

    private void ShowCardPreview(string cardId, string subText, Control anchor)
    {
        if (_cardPreviewPanel == null || !GodotObject.IsInstanceValid(_cardPreviewPanel)
            || _cardPreviewTex == null || _cardPreviewTitle == null || _cardPreviewSub == null)
        {
            return;
        }
        Texture2D? hd = NameResolver.GetCardPortrait(cardId, hd: true);
        if (hd == null)
        {
            HideCardPreview();
            return;
        }
        _cardPreviewTex.Texture = hd;
        _cardPreviewTitle.Text = NameResolver.CardName(cardId);
        _cardPreviewSub.Text = subText;
        _cardPreviewPanel.Visible = true;

        try
        {
            Vector2 vp = _cardPreviewPanel.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
            Rect2 rect = anchor.GetGlobalRect();
            float px = rect.Position.X + 260f;
            if (px + 252f > vp.X - 24f)
            {
                px = MathF.Max(24f, rect.Position.X - 260f);
            }
            float py = rect.Position.Y - 90f;
            py = Math.Clamp(py, 24f, MathF.Max(24f, vp.Y - 264f));
            _cardPreviewPanel.Position = new Vector2(px, py);
        }
        catch { }
    }

    public void Toggle(bool inRun)
    {
        if (Visible)
        {
            Close();
        }
        else
        {
            Open(inRun ? TabKind.CurrentRun : TabKind.Overview);
        }
    }

    private void UpdateResponsiveModalSize()
    {
        if (_modalPanel == null || !GodotObject.IsInstanceValid(_modalPanel))
        {
            return;
        }
        Vector2 vp = _modalPanel.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        if (vp.X <= 100f || vp.Y <= 100f)
        {
            vp = new Vector2(1920f, 1080f);
        }
        float w = Math.Clamp(vp.X - 80f, MathF.Min(960f, vp.X - 24f), 1340f);
        float h = Math.Clamp(vp.Y - 72f, MathF.Min(640f, vp.Y - 24f), 840f);
        _modalPanel.CustomMinimumSize = new Vector2(w, h);
    }

    private void TriggerAsyncReload()
    {
        if (_isLoading)
        {
            return;
        }
        _isLoading = true;
        if (_statusLabel != null && GodotObject.IsInstanceValid(_statusLabel))
        {
            _statusLabel.Text = T("正在加载全量对局历史...", "Loading full run history...");
        }

        string styleDir = _styleDataDir;
        string? stsDir = _sts2AppDataDir;
        string vocabPath = _vocabJsonPath;
        ulong steamId = _localSteamId;
        bool includeNative = _cfg.IncludeVanillaHistory;

        Task.Run(() =>
            {
                NameResolver.EnsureDiskIndexLoaded();
                return AnalyticsAggregator.LoadAllRuns(styleDir, stsDir, vocabPath, steamId, includeNative);
            })
            .ContinueWith(t =>
            {
                Callable.From(() =>
                {
                    _isLoading = false;
                    if (t.IsCompletedSuccessfully)
                    {
                        _cachedRuns = t.Result;
                        _dirty = false;
                    }
                    else if (t.Exception != null)
                    {
                        Log.Warn("Analytics load failed: " + t.Exception.GetBaseException().Message);
                    }
                    if (Visible)
                    {
                        Render();
                    }
                }).CallDeferred();
            });
    }

    private void BuildUi(Node root)
    {
        _layer = new CanvasLayer { Layer = 95, Name = "SpireStyleAnalyticsOverlay" };
        Control full = new Control
        {
            Name = "RootControl",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        full.SetAnchorsPreset(Control.LayoutPreset.FullRect);

        ColorRect dim = new ColorRect
        {
            Color = BgDim,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        ShaderMaterial? blurMat = UiTheme.CreateBackdropBlurMaterial();
        if (blurMat != null)
        {
            dim.Material = blurMat;
        }
        dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        dim.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
            {
                if (_settingsPopover != null && _settingsPopover.Visible)
                {
                    HideSettingsPopover();
                }
                else
                {
                    Close();
                }
            }
        };
        full.AddChild(dim);

        CenterContainer center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        full.AddChild(center);

        _modalPanel = new PanelContainer
        {
            CustomMinimumSize = new Vector2(1280, 780),
            MouseFilter = Control.MouseFilterEnum.Stop,
            ClipChildren = CanvasItem.ClipChildrenMode.AndDraw,
        };
        StyleBoxFlat modalBox = new StyleBoxFlat
        {
            BgColor = ModalBg,
            BorderColor = UiTheme.BorderStrong,
            ShadowSize = 32,
            ShadowColor = new Color(0f, 0f, 0f, 0.58f),
            ShadowOffset = new Vector2(0f, 12f),
            AntiAliasing = true,
        };
        modalBox.SetBorderWidthAll(1);
        modalBox.SetCornerRadiusAll(16);
        modalBox.SetContentMarginAll(0);
        _modalPanel.AddThemeStyleboxOverride("panel", modalBox);
        center.AddChild(_modalPanel);

        // Ambient Aurora gradient backdrop layer inside modal
        ShaderMaterial? auroraMat = UiTheme.CreateAuroraBackdropMaterial();
        if (auroraMat != null)
        {
            ColorRect aurora = new ColorRect
            {
                Material = auroraMat,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                Color = Colors.White,
            };
            aurora.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _modalPanel.AddChild(aurora);
        }

        VBoxContainer mainVBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        mainVBox.AddThemeConstantOverride("separation", 0);
        _modalPanel.AddChild(mainVBox);

        // 1. Airy Frosted Header Surface (decluttered: 3 primary filters + Settings gear + Close)
        PanelContainer headerSurface = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        StyleBoxFlat headerBox = new StyleBoxFlat
        {
            BgColor = HeaderBg,
            BorderColor = SubtleBorder,
            CornerRadiusTopLeft = 16,
            CornerRadiusTopRight = 16,
            BorderWidthBottom = 1,
            ContentMarginLeft = 24,
            ContentMarginRight = 22,
            ContentMarginTop = 14,
            ContentMarginBottom = 14,
        };
        headerSurface.AddThemeStyleboxOverride("panel", headerBox);
        mainVBox.AddChild(headerSurface);

        HBoxContainer header = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        header.AddThemeConstantOverride("separation", 10);
        headerSurface.AddChild(header);

        HBoxContainer brandGroup = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        brandGroup.AddThemeConstantOverride("separation", 10);
        Panel accentBar = MakeAccentStick(4, 22, GoldBright, radius: 2);
        accentBar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        brandGroup.AddChild(accentBar);
        _brandTitleLabel = MakeLabel("", 20, GoldBright, bold: true);
        brandGroup.AddChild(_brandTitleLabel);
        _brandSubLabel = MakeLabel("", 14, TextSub);
        _brandSubLabel.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        brandGroup.AddChild(_brandSubLabel);
        header.AddChild(brandGroup);

        _vanillaBtn = MakeHeaderButton("", () =>
        {
            HideSettingsPopover();
            _filter.VanillaOnly = !_filter.VanillaOnly;
            Render();
        });
        header.AddChild(_vanillaBtn);

        _modeBtn = MakeHeaderButton("", () =>
        {
            HideSettingsPopover();
            _filter.Mode = (RunModeFilter)(((int)_filter.Mode + 1) % 3);
            Render();
        });
        header.AddChild(_modeBtn);

        _outcomeBtn = MakeHeaderButton("", () =>
        {
            HideSettingsPopover();
            _filter.Outcome = (OutcomeFilter)(((int)_filter.Outcome + 1) % 3);
            Render();
        });
        header.AddChild(_outcomeBtn);

        _settingsBtn = MakeHeaderButton("⚙", () =>
        {
            if (_settingsPopover != null && GodotObject.IsInstanceValid(_settingsPopover))
            {
                _settingsPopover.Visible = !_settingsPopover.Visible;
                if (_settingsPopover.Visible && _settingsBtn != null)
                {
                    Vector2 btnGlobal = _settingsBtn.GetGlobalRect().End;
                    _settingsPopover.Position = new Vector2(
                        MathF.Max(16f, btnGlobal.X - 244f),
                        btnGlobal.Y + 8f);
                }
            }
        });
        _settingsBtn.CustomMinimumSize = new Vector2(40, 32);
        _settingsBtn.TooltipText = T("设置（数据贡献 / 语言 / 刷新）", "Settings (Telemetry / Language / Refresh)");
        header.AddChild(_settingsBtn);

        Button closeBtn = MakeHeaderButton("×", Close, dangerHover: true);
        closeBtn.CustomMinimumSize = new Vector2(36, 32);
        ApplyFont(closeBtn, 17, bold: true);
        header.AddChild(closeBtn);

        // 2. Underline Navigation Tab Strip
        PanelContainer tabStrip = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        StyleBoxFlat tabStripBox = new StyleBoxFlat
        {
            BgColor = TabStripBg,
            BorderColor = SubtleBorder,
            BorderWidthBottom = 1,
            ContentMarginLeft = 22,
            ContentMarginRight = 22,
            ContentMarginTop = 0,
            ContentMarginBottom = 0,
        };
        tabStrip.AddThemeStyleboxOverride("panel", tabStripBox);
        mainVBox.AddChild(tabStrip);

        HBoxContainer tabs = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        tabs.AddThemeConstantOverride("separation", 4);
        tabStrip.AddChild(tabs);

        for (int i = 0; i < 5; i++)
        {
            TabKind tk = (TabKind)i;
            Button btn = MakeTabButton("", () =>
            {
                _activeTab = tk;
                if (tk != TabKind.CurrentRun)
                {
                    _selectedRun = null;
                }
                Render();
            });
            _tabButtons[i] = btn;
            tabs.AddChild(btn);
        }

        Control tabSpacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        tabs.AddChild(tabSpacer);

        PanelContainer statusPill = new PanelContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        statusPill.AddThemeStyleboxOverride("panel", MakeFlatBox(CardBg, SubtleBorder, 1, 6, 10, 4));
        _statusLabel = MakeLabel("", 12, TextSub);
        statusPill.AddChild(_statusLabel);
        tabs.AddChild(statusPill);

        // 3. Padded Scrollable Content Body
        ScrollContainer scroll = new ScrollContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        };
        StyleScrollBar(scroll);
        mainVBox.AddChild(scroll);

        MarginContainer contentPad = new MarginContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        contentPad.AddThemeConstantOverride("margin_left", 22);
        contentPad.AddThemeConstantOverride("margin_right", 18);
        contentPad.AddThemeConstantOverride("margin_top", 16);
        contentPad.AddThemeConstantOverride("margin_bottom", 20);
        scroll.AddChild(contentPad);

        _contentBox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        _contentBox.AddThemeConstantOverride("separation", 14);
        contentPad.AddChild(_contentBox);

        BuildSettingsPopover(full);
        BuildCardPreviewPopup(full);
        BuildConsentDialog(full);

        _rootControl = full;
        _layer.AddChild(full);
        root.AddChild(_layer);
        RefreshStaticLabels();
    }

    private void ToggleLanguage()
    {
        Labels.Chinese = !Labels.Chinese;
        _cfg.Language = Labels.Chinese ? "zh" : "en";
        SaveConfigSafe();
        NameResolver.EnsureCurrentLocaleAsync();
        RefreshStaticLabels();
        OnLanguageChanged?.Invoke();
        Render();
    }

    private void RefreshStaticLabels()
    {
        if (_brandTitleLabel != null && GodotObject.IsInstanceValid(_brandTitleLabel))
        {
            _brandTitleLabel.Text = T("杀戮尖塔 II", "Slay the Spire II");
        }
        if (_brandSubLabel != null && GodotObject.IsInstanceValid(_brandSubLabel))
        {
            _brandSubLabel.Text = T("· 战绩与风格分析中心", "· Run & Style Analytics");
        }
        if (_refreshBtn != null && GodotObject.IsInstanceValid(_refreshBtn))
        {
            _refreshBtn.Text = T("↻ 刷新数据", "↻ Refresh Data");
        }
        if (_langBtn != null && GodotObject.IsInstanceValid(_langBtn))
        {
            _langBtn.Text = T("语言: 中文 / EN", "Lang: EN / 中文");
        }
        if (_settingsBtn != null && GodotObject.IsInstanceValid(_settingsBtn))
        {
            _settingsBtn.TooltipText = T("设置（数据贡献 / 语言 / 刷新）", "Settings (Telemetry / Language / Refresh)");
        }
        string[] tabNames =
        {
            T("◆ 本局战绩", "◆ This Run"),
            T("◆ 总览与胜率", "◆ Overview"),
            T("◆ 卡牌抓取率", "◆ Card Picks"),
            T("◆ 打法与运营", "◆ Playstyle"),
            T("◆ 历史对局", "◆ History"),
        };
        for (int i = 0; i < _tabButtons.Length && i < tabNames.Length; i++)
        {
            if (_tabButtons[i] != null && GodotObject.IsInstanceValid(_tabButtons[i]))
            {
                _tabButtons[i].Text = tabNames[i];
            }
        }
        PopulateConsentDialog();
    }

    private void ToggleTelemetryOptIn()
    {
        _cfg.TelemetryEnabled = !_cfg.TelemetryEnabled;
        _cfg.TelemetryPrompted = true;
        SaveConfigSafe();
        SyncHeaderControls();
    }

    private void SaveConfigSafe()
    {
        try
        {
            if (!string.IsNullOrEmpty(Entry.ConfigPath))
            {
                _cfg.Save(Entry.ConfigPath);
            }
        }
        catch (Exception e)
        {
            Log.Warn("save telemetry config failed: " + e.Message);
        }
    }

    private void BuildSettingsPopover(Control full)
    {
        PanelContainer pop = new PanelContainer
        {
            Name = "SettingsPopover",
            Visible = false,
            CustomMinimumSize = new Vector2(244, 0),
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        pop.AddThemeStyleboxOverride("panel", UiTheme.MakeFlatBox(
            new Color(0.082f, 0.110f, 0.178f, 0.96f),
            UiTheme.BorderStrong,
            1,
            12,
            12,
            12,
            shadowSize: 18,
            shadowColor: new Color(0f, 0f, 0f, 0.50f)));

        VBoxContainer v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        v.AddThemeConstantOverride("separation", 8);
        pop.AddChild(v);

        v.AddChild(MakeLabel(T("面板设置", "Preferences"), 12, TextMuted, bold: true));

        _telemetryBtn = MakeHeaderButton("", ToggleTelemetryOptIn);
        _telemetryBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _telemetryBtn.Alignment = HorizontalAlignment.Left;
        v.AddChild(_telemetryBtn);

        _langBtn = MakeHeaderButton("语言: 中文 / EN", () =>
        {
            ToggleLanguage();
            HideSettingsPopover();
        });
        _langBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _langBtn.Alignment = HorizontalAlignment.Left;
        v.AddChild(_langBtn);

        _refreshBtn = MakeHeaderButton("", () =>
        {
            HideSettingsPopover();
            _dirty = true;
            TriggerAsyncReload();
        });
        _refreshBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _refreshBtn.Alignment = HorizontalAlignment.Left;
        v.AddChild(_refreshBtn);

        full.AddChild(pop);
        _settingsPopover = pop;
    }

    private void BuildCardPreviewPopup(Control full)
    {
        PanelContainer p = new PanelContainer
        {
            Name = "CardHoverPreview",
            Visible = false,
            CustomMinimumSize = new Vector2(246, 0),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        p.AddThemeStyleboxOverride("panel", UiTheme.MakeFlatBox(
            new Color(0.055f, 0.074f, 0.125f, 0.98f),
            GoldBorder,
            1,
            12,
            10,
            10,
            shadowSize: 22,
            shadowColor: new Color(0f, 0f, 0f, 0.65f)));

        VBoxContainer v = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        v.AddThemeConstantOverride("separation", 6);
        p.AddChild(v);

        PanelContainer imgFrame = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        imgFrame.AddThemeStyleboxOverride("panel", UiTheme.MakeFlatBox(new Color(0.04f, 0.05f, 0.08f, 1f), SubtleBorder, 1, 6, 1, 1));
        _cardPreviewTex = new TextureRect
        {
            CustomMinimumSize = new Vector2(224, 168),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
            TextureFilter = CanvasItem.TextureFilterEnum.LinearWithMipmapsAnisotropic,
            Modulate = Colors.White,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        imgFrame.AddChild(_cardPreviewTex);
        v.AddChild(imgFrame);

        _cardPreviewTitle = MakeLabel("", 14, GoldBright, bold: true);
        _cardPreviewTitle.HorizontalAlignment = HorizontalAlignment.Center;
        _cardPreviewTitle.MouseFilter = Control.MouseFilterEnum.Ignore;
        v.AddChild(_cardPreviewTitle);

        _cardPreviewSub = MakeLabel("", 12, TextSub);
        _cardPreviewSub.HorizontalAlignment = HorizontalAlignment.Center;
        _cardPreviewSub.MouseFilter = Control.MouseFilterEnum.Ignore;
        v.AddChild(_cardPreviewSub);

        full.AddChild(p);
        _cardPreviewPanel = p;
    }

    private void BuildConsentDialog(Control full)
    {
        Control shade = new Control
        {
            Name = "TelemetryConsentOverlay",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        shade.SetAnchorsPreset(Control.LayoutPreset.FullRect);

        ColorRect bg = new ColorRect
        {
            Color = new Color(0.01f, 0.01f, 0.02f, 0.72f),
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        bg.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        shade.AddChild(bg);

        CenterContainer cc = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        cc.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        shade.AddChild(cc);

        PanelContainer box = new PanelContainer
        {
            CustomMinimumSize = new Vector2(560, 0),
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        StyleBoxFlat modalSb = new StyleBoxFlat
        {
            BgColor = CardBgElevated,
            BorderColor = GoldBright,
            ShadowSize = 24,
            ShadowColor = new Color(0f, 0f, 0f, 0.75f),
            ShadowOffset = new Vector2(0f, 8f),
            ContentMarginLeft = 24,
            ContentMarginRight = 24,
            ContentMarginTop = 20,
            ContentMarginBottom = 20,
        };
        modalSb.SetBorderWidthAll(2);
        modalSb.SetCornerRadiusAll(10);
        box.AddThemeStyleboxOverride("panel", modalSb);
        cc.AddChild(box);

        VBoxContainer v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        v.AddThemeConstantOverride("separation", 12);
        box.AddChild(v);

        _consentVBox = v;
        full.AddChild(shade);
        _consentOverlay = shade;
        PopulateConsentDialog();
    }

    private void PopulateConsentDialog()
    {
        if (_consentVBox == null || !GodotObject.IsInstanceValid(_consentVBox)
            || _consentOverlay == null || !GodotObject.IsInstanceValid(_consentOverlay))
        {
            return;
        }
        ClearChildren(_consentVBox);
        Control shade = _consentOverlay;
        VBoxContainer v = _consentVBox;

        v.AddChild(MakeSectionHeader(
            T("匿名社区数据贡献说明", "Optional Anonymous Community Stats"),
            T("完全自愿 · 可随时关闭", "Opt-in · Toggle anytime"),
            GoldBright));
        v.AddChild(MakeDivider());
        v.AddChild(MakeLabel(
            T("是否愿意开启匿名对局统计贡献，用于汇聚全服胜率、卡牌抓取率及 AI 选牌研究？",
              "Share anonymized run summaries to contribute to community win rates, card pick rates, and AI research?"),
            14, TextLight, bold: true, wrap: true));
        v.AddChild(MakeLabel(
            T("• 默认关闭：完全尊重隐私，顶部「数据贡献」按钮随时可一键开关。",
              "• OFF by default: You can toggle the Telemetry button in the header at any time."),
            13, TextSub, wrap: true));
        v.AddChild(MakeLabel(
            T("• 仅传原版：仅在单人/联机原版完赛局结束时，后台压缩异步发送统计摘要（约 5–15 KB，不卡顿游戏）。",
              "• Vanilla runs only: Sends a small compressed summary (~5–15 KB) asynchronously when a finished vanilla run ends."),
            13, TextSub, wrap: true));
        v.AddChild(MakeLabel(
            T("• 绝对匿名：绝不上传玩家昵称、Steam ID、好友列表、聊天或本地文件路径。",
              "• Fully anonymous: Never collects player names, Steam IDs, friends lists, chat, or local file paths."),
            13, WinGreen, wrap: true));

        HBoxContainer btnRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        btnRow.AddThemeConstantOverride("separation", 12);
        btnRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });

        Button declineBtn = MakeHeaderButton(T("暂不开启", "Not Now"), () =>
        {
            _cfg.TelemetryEnabled = false;
            _cfg.TelemetryPrompted = true;
            SaveConfigSafe();
            shade.Visible = false;
            SyncHeaderControls();
        });
        declineBtn.CustomMinimumSize = new Vector2(110, 36);
        btnRow.AddChild(declineBtn);

        Button acceptBtn = MakeFilterChip(T("同意开启匿名贡献", "Enable Anonymous Sharing"), WinGreen, selected: true, () =>
        {
            _cfg.TelemetryEnabled = true;
            _cfg.TelemetryPrompted = true;
            SaveConfigSafe();
            shade.Visible = false;
            SyncHeaderControls();
        });
        acceptBtn.CustomMinimumSize = new Vector2(180, 36);
        btnRow.AddChild(acceptBtn);

        v.AddChild(btnRow);
    }

    private void StyleScrollBar(ScrollContainer scroll)
    {
        try
        {
            VScrollBar vbar = scroll.GetVScrollBar();
            if (vbar == null || !GodotObject.IsInstanceValid(vbar))
            {
                return;
            }
            vbar.CustomMinimumSize = new Vector2(8f, 0f);

            StyleBoxFlat track = new StyleBoxFlat
            {
                BgColor = new Color(0.04f, 0.045f, 0.065f, 0.65f),
            };
            track.SetCornerRadiusAll(4);

            StyleBoxFlat grabber = new StyleBoxFlat
            {
                BgColor = new Color(0.32f, 0.36f, 0.46f, 0.72f),
            };
            grabber.SetCornerRadiusAll(4);

            StyleBoxFlat grabberHover = new StyleBoxFlat
            {
                BgColor = GoldBorder,
            };
            grabberHover.SetCornerRadiusAll(4);

            vbar.AddThemeStyleboxOverride("scroll", track);
            vbar.AddThemeStyleboxOverride("grabber", grabber);
            vbar.AddThemeStyleboxOverride("grabber_highlight", grabberHover);
            vbar.AddThemeStyleboxOverride("grabber_pressed", MakeFlatBox(GoldBright, GoldBright, 0, 4, 0, 0));
        }
        catch { }
    }

    private void Render(bool animateCharts = true)
    {
        if (_contentBox == null || !GodotObject.IsInstanceValid(_contentBox))
        {
            return;
        }
        _chartAnim.Reset();
        _chartAnim.Instant = !animateCharts;
        ClearChildren(_contentBox);
        HideCardPreview();
        SyncHeaderControls();

        List<WhoCarriedSummary> allRuns = _cachedRuns ?? new List<WhoCarriedSummary>();
        _filter.Character = _activeTab switch
        {
            TabKind.CardPicks => _cardPicksCharacter,
            TabKind.Playstyle => _playstyleCharacter,
            TabKind.History => _historyCharacter,
            _ => "ALL",
        };
        AggregatedReport report = AnalyticsAggregator.BuildReport(allRuns, _filter);
        if (_filter.Character != "ALL" &&
            !report.AvailableCharacters.Any(c => string.Equals(c, _filter.Character, StringComparison.OrdinalIgnoreCase)))
        {
            if (_activeTab == TabKind.CardPicks)
            {
                _cardPicksCharacter = "ALL";
            }
            else if (_activeTab == TabKind.Playstyle)
            {
                _playstyleCharacter = "ALL";
            }
            else if (_activeTab == TabKind.History)
            {
                _historyCharacter = "ALL";
            }
            _filter.Character = "ALL";
            report = AnalyticsAggregator.BuildReport(allRuns, _filter);
        }

        if (_statusLabel != null && GodotObject.IsInstanceValid(_statusLabel))
        {
            string charSuffix = _filter.Character != "ALL" ? $" ({NameResolver.CharName(_filter.Character)})" : "";
            _statusLabel.Text = _isLoading
                ? T("正在扫描历史记录...", "Scanning run history...")
                : T($"共 {report.TotalLoadedRuns} 局 · 筛选 {report.FilteredRunsCount} 局{charSuffix}",
                    $"{report.TotalLoadedRuns} total · {report.FilteredRunsCount} shown{charSuffix}");
        }

        switch (_activeTab)
        {
            case TabKind.CurrentRun:
                RenderCurrentRunTab(allRuns);
                break;
            case TabKind.Overview:
                RenderOverviewTab(report);
                break;
            case TabKind.CardPicks:
                RenderCardPicksTab(report);
                break;
            case TabKind.Playstyle:
                RenderPlaystyleTab(report);
                break;
            case TabKind.History:
                RenderHistoryTab(report);
                break;
        }
        if (_rootControl != null && GodotObject.IsInstanceValid(_rootControl))
        {
            _chartAnim.Start(_rootControl);
        }
    }

    private void SyncHeaderControls()
    {
        if (_vanillaBtn != null)
        {
            _vanillaBtn.Text = T(
                _filter.VanillaOnly ? "仅看原版 ✓" : "包含模组局",
                _filter.VanillaOnly ? "Vanilla Only ✓" : "Include Modded");
            Color accent = _filter.VanillaOnly ? WinGreen : SubtleBorder;
            Color bg = _filter.VanillaOnly ? Tint(WinGreen, 0.16f, CardBg) : CardBg;
            _vanillaBtn.AddThemeStyleboxOverride("normal", MakeFlatBox(bg, accent, 1, 6, 12, 6));
            _vanillaBtn.AddThemeColorOverride("font_color", _filter.VanillaOnly ? WinGreen : TextLight);
        }
        if (_modeBtn != null)
        {
            _modeBtn.Text = _filter.Mode switch
            {
                RunModeFilter.Solo => T("模式: 仅单人", "Mode: Solo"),
                RunModeFilter.Coop => T("模式: 仅联机", "Mode: Co-op"),
                _ => T("模式: 全部", "Mode: All"),
            };
        }
        if (_outcomeBtn != null)
        {
            _outcomeBtn.Text = _filter.Outcome switch
            {
                OutcomeFilter.Victory => T("结局: 仅胜利", "Result: Victory"),
                OutcomeFilter.Defeat => T("结局: 仅失败", "Result: Defeat"),
                _ => T("结局: 全部", "Result: All"),
            };
        }
        if (_telemetryBtn != null)
        {
            bool on = _cfg.TelemetryEnabled;
            _telemetryBtn.Text = T(
                on ? "数据贡献: 开 ✓" : "数据贡献: 关",
                on ? "Telemetry: ON ✓" : "Telemetry: OFF");
            _telemetryBtn.TooltipText = T(
                "开启后在原版完赛局结束时，后台匿名上传对局与抓牌统计（不含昵称与 Steam ID）",
                "When enabled, uploads anonymous summaries (~5-15 KB) after finished vanilla runs (no names or Steam IDs).");
            Color accent = on ? WinGreen : SubtleBorder;
            Color bg = on ? Tint(WinGreen, 0.16f, CardBg) : CardBg;
            _telemetryBtn.AddThemeStyleboxOverride("normal", MakeFlatBox(bg, accent, 1, 6, 12, 6));
            _telemetryBtn.AddThemeColorOverride("font_color", on ? WinGreen : TextSub);
        }
        for (int i = 0; i < _tabButtons.Length; i++)
        {
            bool active = (int)_activeTab == i;
            StyleBoxFlat normal = active
                ? new StyleBoxFlat
                {
                    BgColor = new Color(GoldPrimary.R, GoldPrimary.G, GoldPrimary.B, 0.11f),
                    BorderColor = GoldBright,
                    BorderWidthBottom = 3,
                    ContentMarginLeft = 14,
                    ContentMarginRight = 14,
                    ContentMarginTop = 10,
                    ContentMarginBottom = 10,
                }
                : new StyleBoxFlat
                {
                    BgColor = Colors.Transparent,
                    BorderColor = Colors.Transparent,
                    BorderWidthBottom = 3,
                    ContentMarginLeft = 14,
                    ContentMarginRight = 14,
                    ContentMarginTop = 10,
                    ContentMarginBottom = 10,
                };
            StyleBoxFlat hover = new StyleBoxFlat
            {
                BgColor = new Color(1f, 1f, 1f, 0.05f),
                BorderColor = active ? GoldBright : new Color(GoldBorder.R, GoldBorder.G, GoldBorder.B, 0.45f),
                BorderWidthBottom = 3,
                ContentMarginLeft = 14,
                ContentMarginRight = 14,
                ContentMarginTop = 10,
                ContentMarginBottom = 10,
            };
            _tabButtons[i].AddThemeStyleboxOverride("normal", normal);
            _tabButtons[i].AddThemeStyleboxOverride("hover", hover);
            _tabButtons[i].AddThemeStyleboxOverride("pressed", hover);
            _tabButtons[i].AddThemeColorOverride("font_color", active ? GoldBright : TextSub);
            _tabButtons[i].AddThemeColorOverride("font_hover_color", TextLight);
        }
    }

    // ------------------------------------------------------------------
    // Tab 1: 本局战绩 (Current / Inspected Run)
    // ------------------------------------------------------------------

    private void RenderCurrentRunTab(IReadOnlyList<WhoCarriedSummary> allRuns)
    {
        WhoCarriedSummary? target = _selectedRun ?? _liveSummary ?? allRuns.FirstOrDefault();
        if (_selectedRun != null)
        {
            HBoxContainer backBar = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            backBar.AddThemeConstantOverride("separation", 10);
            backBar.AddChild(MakeHeaderButton(T("‹ 返回当前/最新对局", "‹ Back to Live / Latest Run"), () =>
            {
                _selectedRun = null;
                Render();
            }));
            backBar.AddChild(MakeBadgePill(
                T($"正在查看历史对局 · {ShortDate(target?.StartedAt ?? "")}",
                  $"Viewing Past Run · {ShortDate(target?.StartedAt ?? "")}"),
                AccentBlue));
            _contentBox!.AddChild(backBar);
        }

        if (target == null)
        {
            PanelContainer emptyCard = MakeCard(accentLeft: GoldPrimary);
            VBoxContainer ev = new VBoxContainer();
            ev.AddThemeConstantOverride("separation", 6);
            emptyCard.AddChild(ev);
            ev.AddChild(MakeLabel(T("暂无对局数据", "No Run Data Yet"), 16, GoldBright, bold: true));
            ev.AddChild(MakeLabel(
                T("开始单人或多人联机游玩一局后，这里会实时显示完整战斗与队友贡献分析。",
                  "Start a solo or co-op run to see live combat stats, damage shares, and teammate breakdowns here."),
                14, TextSub, wrap: true));
            _contentBox!.AddChild(emptyCard);
            return;
        }

        // Hero Banner Card
        string outText = OutcomeLabel(target.Outcome);
        Color outColor = OutcomeColor(target.Outcome);
        PlayerRunStats? primaryPlayer = target.GetLocalPlayer() ?? target.Players.FirstOrDefault();
        string heroTitle = target.IsMultiplayer
            ? T($"多人联机 ({target.Players.Count}人) · 进阶 {target.Ascension}",
                $"Co-op ({target.Players.Count}P) · Ascension {target.Ascension}")
            : T($"{(primaryPlayer != null ? NameResolver.CharName(primaryPlayer.Character) : "未知角色")} · 进阶 {target.Ascension}",
                $"{(primaryPlayer != null ? NameResolver.CharName(primaryPlayer.Character) : "Unknown")} · Ascension {target.Ascension}");

        PanelContainer hdrCard = MakeCard(accentLeft: outColor, bg: CardBgElevated, padH: 18, padV: 14);
        HBoxContainer heroRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        heroRow.AddThemeConstantOverride("separation", 16);
        hdrCard.AddChild(heroRow);

        VBoxContainer heroLeft = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        heroLeft.AddThemeConstantOverride("separation", 8);
        heroRow.AddChild(heroLeft);

        HBoxContainer titleRow = new HBoxContainer();
        titleRow.AddThemeConstantOverride("separation", 10);
        PanelContainer outPill = MakeBadgePill(outText, outColor, strong: true);
        outPill.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        titleRow.AddChild(outPill);
        titleRow.AddChild(MakeLabel(heroTitle, 20, TextLight, bold: true));
        PanelContainer floorPill = MakeBadgePill(
            T($"第{target.Act}幕 第{target.Floor}层", $"Act {target.Act} · Floor {target.Floor}"),
            GoldPrimary);
        floorPill.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        titleRow.AddChild(floorPill);
        heroLeft.AddChild(titleRow);

        HBoxContainer metaRow = new HBoxContainer();
        metaRow.AddThemeConstantOverride("separation", 8);
        metaRow.AddChild(MakeBadgePill(T(target.IsMultiplayer ? "多人联机" : "单人模式", target.IsMultiplayer ? "Co-op" : "Solo"), AccentBlue));
        metaRow.AddChild(MakeBadgePill(T(target.HasModdedContent ? "含模组" : "原版", target.HasModdedContent ? "Modded" : "Vanilla"), target.HasModdedContent ? AccentAmber : WinGreen));
        metaRow.AddChild(MakeBadgePill(T(target.SourceTag == "recorded" ? "本模组实时记录" : "游戏历史存档", target.SourceTag == "recorded" ? "Live Recorded" : "Game History"), TextSub));
        string killedBy = NameResolver.EncounterOrMonsterName(target.KilledBy);
        if (!string.IsNullOrEmpty(killedBy))
        {
            metaRow.AddChild(MakeBadgePill(T($"死于: {killedBy}", $"Slain by: {killedBy}"), LossRed, strong: true));
        }
        heroLeft.AddChild(metaRow);

        VBoxContainer heroRight = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        heroRight.AddThemeConstantOverride("separation", 4);
        Label dmgHdr = MakeLabel(T(target.HasCombatStats ? "团队总伤害" : "对局时间", target.HasCombatStats ? "Team Total Damage" : "Run Date"), 12, TextSub);
        dmgHdr.HorizontalAlignment = HorizontalAlignment.Right;
        heroRight.AddChild(dmgHdr);
        Label dmgBig = MakeLabel(
            target.HasCombatStats ? $"{target.TotalTeamDamage():N0}" : ShortDate(target.StartedAt),
            target.HasCombatStats ? 24 : 16,
            GoldBright,
            bold: true);
        dmgBig.HorizontalAlignment = HorizontalAlignment.Right;
        heroRight.AddChild(dmgBig);
        if (target.HasCombatStats)
        {
            Label timeLbl = MakeLabel(T($"开始于 {ShortDate(target.StartedAt)}", $"Started {ShortDate(target.StartedAt)}"), 11, TextMuted);
            timeLbl.HorizontalAlignment = HorizontalAlignment.Right;
            heroRight.AddChild(timeLbl);
        }
        heroRow.AddChild(heroRight);
        _contentBox!.AddChild(hdrCard);

        // Player Scoreboards
        int teamDmg = Math.Max(1, target.TotalTeamDamage());
        List<PlayerRunStats> ranked = target.Players
            .OrderByDescending(p => p.TotalDamage)
            .ThenByDescending(p => p.BlockGenerated)
            .ToList();

        // Co-op team damage share Pie Chart card
        if (target.HasCombatStats && target.IsMultiplayer && ranked.Count > 1 && target.TotalTeamDamage() > 0)
        {
            PanelContainer pieCard = UiTheme.MakeGlassCard(padH: 18, padV: 14);
            VBoxContainer pieWrap = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            pieWrap.AddThemeConstantOverride("separation", 10);
            pieCard.AddChild(pieWrap);
            pieWrap.AddChild(MakeSectionHeader(T("全队伤害占比饼图", "Team Damage Share"), T($"总伤害 {teamDmg:N0}", $"Total {teamDmg:N0}"), GoldPrimary));

            HBoxContainer pieBody = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            pieBody.AddThemeConstantOverride("separation", 24);
            var teamSlices = ranked.Select(pl => (CharacterAccent(pl.Character), (double)Math.Max(0, pl.TotalDamage))).ToList();
            pieBody.AddChild(UiCharts.MakePieChart(teamSlices, "", "", diameter: 140f, filledPie: true, anim: _chartAnim));

            VBoxContainer leg = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            leg.AddThemeConstantOverride("separation", 8);
            foreach (PlayerRunStats pl in ranked)
            {
                double pct = 100.0 * pl.TotalDamage / teamDmg;
                leg.AddChild(MakeLegendRow(CharacterAccent(pl.Character), $"{DisplayPlayerName(pl)} ({NameResolver.CharName(pl.Character)})", $"{pl.TotalDamage:N0} ({pct:0.0}%)"));
            }
            pieBody.AddChild(leg);
            pieWrap.AddChild(pieBody);
            _contentBox.AddChild(pieCard);
        }

        HBoxContainer cardsRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        cardsRow.AddThemeConstantOverride("separation", 12);
        _contentBox.AddChild(cardsRow);

        for (int idx = 0; idx < ranked.Count; idx++)
        {
            PlayerRunStats p = ranked[idx];
            double dmgShare = target.HasCombatStats ? (100.0 * p.TotalDamage / teamDmg) : 0.0;
            bool isCarry = idx == 0 && target.HasCombatStats && p.TotalDamage > 0;
            Color charAccent = CharacterAccent(p.Character);
            Color topAccent = isCarry && target.IsMultiplayer ? GoldBright : charAccent;

            PanelContainer pCard = MakeCard(
                accentTop: topAccent,
                border: isCarry ? GoldBorder : SubtleBorder,
                bg: CardBg,
                padH: 16,
                padV: 14);
            VBoxContainer pv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            pv.AddThemeConstantOverride("separation", 10);
            pCard.AddChild(pv);

            // Player Header Row
            HBoxContainer pHead = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            pHead.AddThemeConstantOverride("separation", 8);
            if (isCarry && target.IsMultiplayer)
            {
                pHead.AddChild(MakeBadgePill(T("全场凯瑞", "MVP / Carry"), GoldBright, strong: true));
            }
            else if (target.IsMultiplayer)
            {
                pHead.AddChild(MakeBadgePill($"#{idx + 1}", TextSub));
            }
            string meTag = p.IsMe && target.IsMultiplayer ? T(" (我)", " (You)") : "";
            pHead.AddChild(UiTheme.MakeRoundedThumb(NameResolver.GetCharacterIcon(p.Character), new Vector2(28, 28), 14, charAccent, "•"));
            pHead.AddChild(MakeLabel($"{DisplayPlayerName(p)}{meTag}", 17, isCarry ? GoldBright : TextLight, bold: true));
            pHead.AddChild(MakeBadgePill(NameResolver.CharName(p.Character), charAccent));
            if (p.Deaths > 0)
            {
                pHead.AddChild(MakeBadgePill(T($"倒地 ×{p.Deaths}", $"Down ×{p.Deaths}"), LossRed));
            }
            Control pSpacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            pHead.AddChild(pSpacer);
            pHead.AddChild(MakeLabel(
                T($"生命 {p.FinalHp}/{p.FinalMaxHp} · {p.Deck.Count}牌 · {p.Relics.Count}遗物",
                  $"HP {p.FinalHp}/{p.FinalMaxHp} · {p.Deck.Count} cards · {p.Relics.Count} relics"),
                12, TextSub));
            pv.AddChild(pHead);

            if (target.HasCombatStats)
            {
                // Damage Share Bar
                VBoxContainer dmgWrap = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                dmgWrap.AddThemeConstantOverride("separation", 5);
                HBoxContainer dmgLabels = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                dmgLabels.AddChild(MakeLabel(T("总伤害贡献", "Damage Dealt"), 12, TextSub));
                Control dSpacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                dmgLabels.AddChild(dSpacer);
                dmgLabels.AddChild(MakeLabel($"{p.TotalDamage:N0} ({dmgShare:0.0}%)", 14, GoldBright, bold: true));
                dmgWrap.AddChild(dmgLabels);
                dmgWrap.AddChild(MakeSleekBar(dmgShare / 100.0, topAccent, 10f));
                pv.AddChild(dmgWrap);

                // 4-Column Stat Tile Grid
                GridContainer tileGrid = new GridContainer
                {
                    Columns = 4,
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                };
                tileGrid.AddThemeConstantOverride("h_separation", 8);
                tileGrid.AddThemeConstantOverride("v_separation", 8);
                tileGrid.AddChild(MakeStatTile(T("总格挡", "Block"), $"{p.BlockGenerated:N0}", AccentBlue));
                tileGrid.AddChild(MakeStatTile(T("承伤", "Dmg Taken"), $"{p.DamageTaken:N0}", p.DamageTaken > 0 ? LossRed : TextLight));
                tileGrid.AddChild(MakeStatTile(T("治疗", "Healed"), $"{p.HpHealed:N0}", WinGreen));
                tileGrid.AddChild(MakeStatTile(T("击杀 / 破盾", "Kills / Brk"), $"{p.Kills} / {p.BlockBrokenDamage:N0}", TextLight));
                tileGrid.AddChild(MakeStatTile(T("单回合峰值", "Max Turn"), $"{p.MaxTurnDamage:N0}", GoldPrimary));
                tileGrid.AddChild(MakeStatTile(
                    T("出牌总数", "Cards Played"),
                    $"{p.CardsPlayed:N0}",
                    TextLight,
                    T($"攻{p.AttacksPlayed} 技{p.SkillsPlayed} 能{p.PowersPlayed}",
                      $"A:{p.AttacksPlayed} S:{p.SkillsPlayed} P:{p.PowersPlayed}")));
                tileGrid.AddChild(MakeStatTile(T("施加负面", "Debuffs"), T($"{p.DebuffsApplied:N0} 层", $"{p.DebuffsApplied:N0}"), AccentPurple));
                tileGrid.AddChild(MakeStatTile(
                    T("金币收支", "Gold +/-"),
                    $"+{p.GoldGained} / -{p.GoldSpent}",
                    AccentAmber,
                    T($"耗能 {p.EnergySpent} · 药水 {p.PotionsUsed}",
                      $"Energy {p.EnergySpent} · Potions {p.PotionsUsed}")));
                pv.AddChild(tileGrid);

                if (target.IsMultiplayer && (p.BlockGivenToTeammates > 0 || p.BuffsGivenToTeammates > 0))
                {
                    HBoxContainer coopRow = new HBoxContainer();
                    coopRow.AddThemeConstantOverride("separation", 8);
                    coopRow.AddChild(MakeBadgePill(
                        T($"支援队友: 格挡 +{p.BlockGivenToTeammates} · 增益 +{p.BuffsGivenToTeammates}",
                          $"Team Support: Block +{p.BlockGivenToTeammates} · Buffs +{p.BuffsGivenToTeammates}"),
                        WinGreen, strong: true));
                    pv.AddChild(coopRow);
                }
            }
            else
            {
                GridContainer basicGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                basicGrid.AddThemeConstantOverride("h_separation", 8);
                basicGrid.AddChild(MakeStatTile(T("承伤", "Dmg Taken"), $"{p.DamageTaken:N0}", LossRed));
                basicGrid.AddChild(MakeStatTile(T("治疗", "Healed"), $"{p.HpHealed:N0}", WinGreen));
                basicGrid.AddChild(MakeStatTile(T("金币收支", "Gold +/-"), $"+{p.GoldGained} / -{p.GoldSpent}", AccentAmber));
                pv.AddChild(basicGrid);
                pv.AddChild(MakeLabel(
                    T("注：游戏原生历史存档仅含宏观统计，不含逐卡战斗伤害明细。",
                      "Note: Native game history saves contain macro stats only (per-card combat breakdowns are recorded in live runs)."),
                    12, TextMuted, wrap: true));
            }

            // Top-5 Damage Sources (Side-by-side: Filled Pie Chart + Big Crisp Card Portraits & Gradient Bars)
            if (p.DamageBySource.Count > 0)
            {
                pv.AddChild(MakeDivider());
                pv.AddChild(MakeSectionHeader(T("伤害来源分布 (前 5 + 其他)", "Damage Sources (Top 5 + Other)"), T("悬停卡牌行可放大预览立绘", "Hover rows for HD art"), AccentBlue));

                var top5 = p.DamageBySource.OrderByDescending(x => x.Value).Take(5).ToList();
                int top5Sum = top5.Sum(x => x.Value);
                int otherDmg = Math.Max(0, p.TotalDamage - top5Sum);
                Color[] piePalette = { GoldBright, WinGreen, AccentBlue, AccentPurple, AccentAmber, TextMuted };
                List<(Color Color, double Value)> srcSlices = new();
                for (int si = 0; si < top5.Count; si++)
                {
                    srcSlices.Add((piePalette[si % piePalette.Length], top5[si].Value));
                }
                if (otherDmg > 0)
                {
                    srcSlices.Add((TextMuted, otherDmg));
                }

                HBoxContainer srcSplit = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                srcSplit.AddThemeConstantOverride("separation", 20);

                if (ranked.Count <= 2)
                {
                    srcSplit.AddChild(UiCharts.MakePieChart(srcSlices, "", "", diameter: 146f, filledPie: true, anim: _chartAnim));
                }

                VBoxContainer srcList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
                srcList.AddThemeConstantOverride("separation", 8);
                for (int si = 0; si < top5.Count; si++)
                {
                    var kv = top5[si];
                    double spct = p.TotalDamage > 0 ? (double)kv.Value / p.TotalDamage : 0.0;
                    Color sc = piePalette[si % piePalette.Length];

                    PanelContainer rowWrap = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                    rowWrap.AddThemeStyleboxOverride("panel", MakeFlatBox(RowAltBg, Colors.Transparent, 0, 8, 8, 4));
                    HBoxContainer srcRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                    srcRow.AddThemeConstantOverride("separation", 10);
                    rowWrap.AddChild(srcRow);

                    srcRow.AddChild(UiTheme.MakeRoundedThumb(NameResolver.GetCardPortrait(kv.Key), new Vector2(56, 42), 6, sc, "⚔"));
                    Label sName = MakeLabel(NameResolver.CardName(kv.Key), 13, TextLight, bold: si == 0);
                    sName.CustomMinimumSize = new Vector2(138, 0);
                    srcRow.AddChild(sName);

                    Control sBar = MakeSleekBar(spct, sc, 10f);
                    srcRow.AddChild(sBar);

                    Label sVal = MakeLabel($"{kv.Value:N0} ({100.0 * spct:0.0}%)", 12, si == 0 ? GoldBright : TextSub, bold: si == 0);
                    sVal.CustomMinimumSize = new Vector2(112, 0);
                    sVal.HorizontalAlignment = HorizontalAlignment.Right;
                    srcRow.AddChild(sVal);

                    AttachCardHover(rowWrap, kv.Key, T($"累计伤害 {kv.Value:N0} ({100.0 * spct:0.0}%)", $"Total {kv.Value:N0} ({100.0 * spct:0.0}%)"));
                    srcList.AddChild(rowWrap);
                }
                srcSplit.AddChild(srcList);
                pv.AddChild(srcSplit);
            }
            cardsRow.AddChild(pCard);
        }

        // Awards Grid
        if (target.Awards.Count > 0)
        {
            PanelContainer awCard = MakeCard();
            VBoxContainer awBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            awBox.AddThemeConstantOverride("separation", 10);
            awCard.AddChild(awBox);
            awBox.AddChild(MakeSectionHeader(T("本局称号榜", "Run Awards"), T($"共 {target.Awards.Count} 项", $"{target.Awards.Count} awards"), GoldPrimary));

            GridContainer grid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            grid.AddThemeConstantOverride("h_separation", 10);
            grid.AddThemeConstantOverride("v_separation", 10);
            awBox.AddChild(grid);

            foreach (AwardRecord aw in target.Awards)
            {
                Color awColor = AwardAccent(aw.Id);
                PanelContainer badge = MakeCard(accentLeft: awColor, border: SubtleBorder, bg: CardBgElevated, padH: 12, padV: 10);
                VBoxContainer bv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                bv.AddThemeConstantOverride("separation", 3);
                badge.AddChild(bv);
                string awTitle = T(aw.TitleZh, string.IsNullOrWhiteSpace(aw.TitleEn) ? aw.TitleZh : aw.TitleEn);
                bv.AddChild(MakeLabel(awTitle, 14, awColor, bold: true));
                bv.AddChild(MakeLabel(AwardValueText(aw), 15, TextLight, bold: true));
                bv.AddChild(MakeLabel($"{DisplayPlayerNameText(aw.WinnerName, false, aw.WinnerCharacter)} · {NameResolver.CharName(aw.WinnerCharacter)}", 12, TextSub));
                grid.AddChild(badge);
            }
            _contentBox.AddChild(awCard);
        }

        // Fight Timeline
        if (target.Fights.Count > 0)
        {
            PanelContainer fCard = MakeCard();
            VBoxContainer fBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            fBox.AddThemeConstantOverride("separation", 8);
            fCard.AddChild(fBox);
            int shownFights = Math.Min(18, target.Fights.Count);
            fBox.AddChild(MakeSectionHeader(T("战斗伤害时间线", "Combat Damage Timeline"), T($"最近 {shownFights} 场 · 金线输出 / 红线承伤", $"Last {shownFights} fights · Gold dmg / Red taken"), AccentBlue));

            if (target.Fights.Count >= 2)
            {
                var recentFights = target.Fights.TakeLast(18).ToList();
                int maxVal = Math.Max(20, recentFights.Max(fr => Math.Max(fr.DamageByPlayer.Values.Sum(), fr.DamageTakenByPlayer.Values.Sum())));
                var dealtSeries = new LineSeries
                {
                    Name = T("输出", "Dealt"),
                    Color = GoldBright,
                    FillArea = true,
                    Points = recentFights.Select(fr => ((double)fr.DamageByPlayer.Values.Sum(), (Color?)GoldBright)).ToList(),
                };
                var takenSeries = new LineSeries
                {
                    Name = T("承伤", "Taken"),
                    Color = LossRed,
                    FillArea = false,
                    Points = recentFights.Select(fr => ((double)fr.DamageTakenByPlayer.Values.Sum(), (Color?)LossRed)).ToList(),
                };
                var xLabels = recentFights.Select(fr => $"F{fr.Floor}").ToList();
                var yGuides = new (double, string)[] { (0, "0"), (maxVal * 0.5, $"{(int)(maxVal * 0.5)}"), (maxVal, $"{maxVal}") };
                fBox.AddChild(UiCharts.MakeLineChart(new[] { dealtSeries, takenSeries }, xLabels, 0, maxVal, yGuides, height: 148f, anim: _chartAnim));
            }

            int fIdx = 0;
            foreach (FightRecord fr in target.Fights.TakeLast(18))
            {
                PanelContainer rowPanel = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                rowPanel.AddThemeStyleboxOverride("panel", MakeFlatBox(fIdx % 2 == 0 ? RowAltBg : CardBgElevated, Colors.Transparent, 0, 6, 10, 6));
                fIdx++;

                HBoxContainer row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                row.AddThemeConstantOverride("separation", 10);
                rowPanel.AddChild(row);

                Label fl = MakeLabel(T($"第{fr.Floor}层", $"F{fr.Floor}"), 12, GoldPrimary, bold: true);
                fl.CustomMinimumSize = new Vector2(54, 0);
                row.AddChild(fl);

                Color roomCol = RoomAccent(fr.RoomType);
                row.AddChild(MakeBadgePill(NameResolver.RoomName(fr.RoomType), roomCol));

                string encName = NameResolver.EncounterOrMonsterName(fr.Encounter);
                Label encLbl = MakeLabel(string.IsNullOrEmpty(encName) ? T("未知遭遇", "Unknown Encounter") : encName, 13, TextLight);
                encLbl.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                row.AddChild(encLbl);

                row.AddChild(MakeLabel(T($"{fr.Turns} 回合", $"{fr.Turns}T"), 12, TextMuted));

                string parts = string.Join("  |  ", ranked.Select(p =>
                {
                    fr.DamageByPlayer.TryGetValue(p.Seat, out int d);
                    fr.DamageTakenByPlayer.TryGetValue(p.Seat, out int dt);
                    return ranked.Count > 1
                        ? T($"{DisplayPlayerName(p)} 伤{d}/承{dt}", $"{DisplayPlayerName(p)} D:{d}/T:{dt}")
                        : T($"输出 {d:N0} · 承伤 {dt:N0}", $"Dmg {d:N0} · Taken {dt:N0}");
                }));
                row.AddChild(MakeLabel(parts, 12, TextSub));
                fBox.AddChild(rowPanel);
            }
            _contentBox.AddChild(fCard);
        }

        // Final Decks as Card Chips
        PanelContainer dCard = MakeCard();
        VBoxContainer dBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        dBox.AddThemeConstantOverride("separation", 10);
        dCard.AddChild(dBox);
        dBox.AddChild(MakeSectionHeader(T("最终卡组与单卡伤害", "Final Deck & Card Damage"), T("按累计伤害排序", "Sorted by total damage"), GoldPrimary));

        foreach (PlayerRunStats p in ranked)
        {
            HBoxContainer ph = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            ph.AddThemeConstantOverride("separation", 8);
            ph.AddChild(MakeLabel(DisplayPlayerName(p), 14, TextLight, bold: true));
            ph.AddChild(MakeBadgePill(NameResolver.CharName(p.Character), CharacterAccent(p.Character)));
            ph.AddChild(MakeLabel(T($"共 {p.Deck.Count} 张", $"{p.Deck.Count} cards"), 12, TextSub));
            dBox.AddChild(ph);

            HFlowContainer chipFlow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            chipFlow.AddThemeConstantOverride("h_separation", 6);
            chipFlow.AddThemeConstantOverride("v_separation", 6);

            var grouped = p.Deck
                .GroupBy(c => new { Name = NameResolver.CardName(c.Id), c.Upgraded })
                .Select(g => new { g.Key.Name, g.Key.Upgraded, Cnt = g.Count(), Dmg = g.Sum(x => x.DamageDealt) })
                .OrderByDescending(x => x.Dmg)
                .ThenBy(x => x.Name);

            foreach (var card in grouped)
            {
                string title = card.Name + (card.Upgraded ? "+" : "") + (card.Cnt > 1 ? $" ×{card.Cnt}" : "");
                string text = card.Dmg > 0 ? $"{title} · {card.Dmg:N0}" : title;
                Color chipAccent = card.Dmg > 0 ? GoldPrimary : (card.Upgraded ? WinGreen : SubtleBorder);
                Color chipBg = card.Dmg > 0
                    ? Tint(GoldPrimary, 0.14f, CardBgElevated)
                    : (card.Upgraded ? Tint(WinGreen, 0.12f, CardBgElevated) : CardBgElevated);
                PanelContainer chip = new PanelContainer();
                chip.AddThemeStyleboxOverride("panel", MakeFlatBox(chipBg, chipAccent, 1, 5, 9, 4));
                chip.AddChild(MakeLabel(text, 12, card.Upgraded || card.Dmg > 0 ? TextLight : TextSub, bold: card.Dmg > 0));
                chipFlow.AddChild(chip);
            }
            dBox.AddChild(chipFlow);
        }
        _contentBox.AddChild(dCard);
    }

    // ------------------------------------------------------------------
    // Tab 2: Overview & Win Rates
    // ------------------------------------------------------------------

    private void RenderOverviewTab(AggregatedReport r)
    {
        if (r.FilteredRunsCount == 0)
        {
            PanelContainer empty = MakeCard(accentLeft: AccentAmber);
            empty.AddChild(MakeLabel(
                T("当前筛选条件下暂无对局数据，可尝试切换顶部「仅看原版 / 包含模组局」或模式筛选。",
                  "No runs match the current filters. Try toggling 'Vanilla Only / Include Modded' or Mode in the header."),
                15, TextSub, wrap: true));
            _contentBox!.AddChild(empty);
            return;
        }

        // Top 4 KPI Hero Cards
        HBoxContainer kpiRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        kpiRow.AddThemeConstantOverride("separation", 12);
        _contentBox!.AddChild(kpiRow);

        kpiRow.AddChild(MakeKpiCard(T("总胜率", "Overall Win Rate"), FormatPct(r.Wins, r.FinishedRuns), T($"{r.Wins} 胜 / {r.FinishedRuns} 完赛局", $"{r.Wins} W / {r.FinishedRuns} finished"), GoldBright));
        kpiRow.AddChild(MakeKpiCard(T("单人胜率", "Solo Win Rate"), FormatPct(r.SoloWins, r.SoloFinished), T($"{r.SoloWins} 胜 / {r.SoloFinished} 完赛局", $"{r.SoloWins} W / {r.SoloFinished} finished"), WinGreen));
        kpiRow.AddChild(MakeKpiCard(T("联机胜率", "Co-op Win Rate"), FormatPct(r.CoopWins, r.CoopFinished), T($"{r.CoopWins} 胜 / {r.CoopFinished} 完赛局", $"{r.CoopWins} W / {r.CoopFinished} finished"), AccentBlue));
        kpiRow.AddChild(MakeKpiCard(T("平均层数 / 牌组", "Avg Floor / Deck"), T($"{r.AvgFloor:0.0} 层", $"Floor {r.AvgFloor:0.0}"), T($"平均卡组 {r.AvgDeckSize:0.0} 张", $"Avg deck {r.AvgDeckSize:0.0} cards"), AccentPurple));

        // 2-Column Visual Trends Row (Rolling Win Rate Line Chart + Floor Trend Line Chart)
        var finishedRecent = r.Runs
            .Where(run => !string.Equals(run.Outcome, "IN_PROGRESS", StringComparison.OrdinalIgnoreCase))
            .Take(40)
            .Reverse()
            .ToList();
        if (finishedRecent.Count >= 3)
        {
            HBoxContainer trendSplit = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            trendSplit.AddThemeConstantOverride("separation", 14);
            _contentBox.AddChild(trendSplit);

            // Left: Rolling 10-run win rate change (%)
            int window = Math.Min(10, Math.Max(3, finishedRecent.Count / 2));
            List<(double Value, Color? PointColor)> wrPts = new();
            List<string> wrLabels = new();
            for (int i = 0; i < finishedRecent.Count; i++)
            {
                int start = Math.Max(0, i - window + 1);
                int cnt = i - start + 1;
                int winsInWin = 0;
                for (int j = start; j <= i; j++)
                {
                    if (string.Equals(finishedRecent[j].Outcome, "VICTORY", StringComparison.OrdinalIgnoreCase)) winsInWin++;
                }
                double pct = 100.0 * winsInWin / cnt;
                wrPts.Add((pct, pct >= 50.0 ? WinGreen : GoldBright));
                wrLabels.Add(ShortDateShort(finishedRecent[i].StartedAt));
            }
            PanelContainer wrCard = UiTheme.MakeGlassCard(padH: 18, padV: 14);
            VBoxContainer wrBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            wrBox.AddThemeConstantOverride("separation", 8);
            wrCard.AddChild(wrBox);
            wrBox.AddChild(MakeSectionHeader(
                T("近期胜率变化折线", "Rolling Win Rate Trend"),
                T($"近 {finishedRecent.Count} 局 · {window} 局滑动均值", $"Last {finishedRecent.Count} runs · {window}-run window"),
                WinGreen));
            wrBox.AddChild(UiCharts.MakeLineChart(
                new[] { new LineSeries { Name = "WR", Color = WinGreen, FillArea = true, Points = wrPts } },
                wrLabels,
                0, 100,
                new (double, string)[] { (0, "0%"), (50, "50%"), (100, "100%") },
                height: 152f,
                anim: _chartAnim));
            trendSplit.AddChild(wrCard);

            // Right: Floor reached trend (last 30 finished runs)
            var floorRecent = finishedRecent.TakeLast(30).ToList();
            int maxFl = Math.Max(48, floorRecent.Max(x => x.Floor));
            var flPts = floorRecent.Select(run =>
            {
                bool isWin = string.Equals(run.Outcome, "VICTORY", StringComparison.OrdinalIgnoreCase);
                return ((double)Math.Max(0, run.Floor), (Color?)(isWin ? WinGreen : LossRed));
            }).ToList();
            var flLabels = floorRecent.Select(run => ShortDateShort(run.StartedAt)).ToList();
            PanelContainer flCard = UiTheme.MakeGlassCard(padH: 18, padV: 14);
            VBoxContainer flBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            flBox.AddThemeConstantOverride("separation", 8);
            flCard.AddChild(flBox);
            flBox.AddChild(MakeSectionHeader(
                T("近期抵达层数变化", "Recent Floor Trend"),
                T($"近 {floorRecent.Count} 局 · 绿点胜利 / 红点失败", $"Last {floorRecent.Count} runs · Green W / Red L"),
                AccentBlue));
            flBox.AddChild(UiCharts.MakeLineChart(
                new[] { new LineSeries { Name = "Floor", Color = AccentBlue, FillArea = true, Points = flPts } },
                flLabels,
                0, maxFl,
                new (double, string)[] { (17, "17F"), (34, "34F"), (48, "48F") },
                height: 152f,
                anim: _chartAnim));
            trendSplit.AddChild(flCard);
        }

        // 2-Column Pie Charts Row: Character Pick Distribution & Run Outcome Breakdown
        if (r.CharacterStats.Count > 0)
        {
            HBoxContainer pieSplit = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            pieSplit.AddThemeConstantOverride("separation", 14);
            _contentBox.AddChild(pieSplit);

            // Character usage solid pie chart
            PanelContainer cpCard = UiTheme.MakeGlassCard(padH: 18, padV: 14);
            VBoxContainer cpBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            cpBox.AddThemeConstantOverride("separation", 10);
            cpCard.AddChild(cpBox);
            cpBox.AddChild(MakeSectionHeader(T("角色出场占比饼图", "Character Share"), T($"共 {r.FilteredRunsCount} 局", $"{r.FilteredRunsCount} runs"), GoldPrimary));

            HBoxContainer cpBody = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            cpBody.AddThemeConstantOverride("separation", 20);
            var topChars = r.CharacterStats.OrderByDescending(c => c.Total).Take(5).ToList();
            int otherChars = Math.Max(0, r.CharacterStats.Sum(c => c.Total) - topChars.Sum(c => c.Total));
            var chSlices = topChars.Select(c => (CharacterAccent(c.Character), (double)c.Total)).ToList();
            if (otherChars > 0) chSlices.Add((TextMuted, otherChars));
            cpBody.AddChild(UiCharts.MakePieChart(chSlices, "", "", diameter: 142f, filledPie: true, anim: _chartAnim));

            VBoxContainer cLeg = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            cLeg.AddThemeConstantOverride("separation", 7);
            int totalAllChars = Math.Max(1, r.CharacterStats.Sum(c => c.Total));
            foreach (CharacterStatRow cr in topChars)
            {
                cLeg.AddChild(MakeLegendRow(CharacterAccent(cr.Character), NameResolver.CharName(cr.Character), $"{cr.Total} ({FormatPct(cr.Total, totalAllChars)})"));
            }
            if (otherChars > 0)
            {
                cLeg.AddChild(MakeLegendRow(TextMuted, T("其他角色", "Others"), $"{otherChars} ({FormatPct(otherChars, totalAllChars)})"));
            }
            cpBody.AddChild(cLeg);
            cpBox.AddChild(cpBody);
            pieSplit.AddChild(cpCard);

            // Outcome donut pie chart (Victory / Defeat / Abandoned)
            int wins = r.Wins;
            int abandoned = r.Runs.Count(run => string.Equals(run.Outcome, "ABANDONED", StringComparison.OrdinalIgnoreCase));
            int defeats = Math.Max(0, r.FinishedRuns - wins - abandoned);
            int otherOut = Math.Max(0, r.FilteredRunsCount - r.FinishedRuns);
            PanelContainer opCard = UiTheme.MakeGlassCard(padH: 18, padV: 14);
            VBoxContainer opBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            opBox.AddThemeConstantOverride("separation", 10);
            opCard.AddChild(opBox);
            opBox.AddChild(MakeSectionHeader(T("胜负结局占比饼图", "Outcome Distribution"), T($"完赛 {r.FinishedRuns} 局", $"{r.FinishedRuns} finished"), WinGreen));

            HBoxContainer opBody = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            opBody.AddThemeConstantOverride("separation", 20);
            opBody.AddChild(UiCharts.MakePieChart(
                new (Color, double)[] { (WinGreen, wins), (LossRed, defeats), (AccentAmber, abandoned), (TextMuted, otherOut) },
                FormatPct(wins, r.FinishedRuns),
                T("总胜率", "Win Rate"),
                diameter: 142f,
                filledPie: false,
                ringThickness: 20f,
                anim: _chartAnim));

            VBoxContainer oLeg = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            oLeg.AddThemeConstantOverride("separation", 8);
            int denom = Math.Max(1, r.FilteredRunsCount);
            oLeg.AddChild(MakeLegendRow(WinGreen, T("胜利", "Victory"), $"{wins} ({FormatPct(wins, denom)})"));
            oLeg.AddChild(MakeLegendRow(LossRed, T("阵亡", "Defeat"), $"{defeats} ({FormatPct(defeats, denom)})"));
            if (abandoned > 0) oLeg.AddChild(MakeLegendRow(AccentAmber, T("放弃", "Abandoned"), $"{abandoned} ({FormatPct(abandoned, denom)})"));
            if (otherOut > 0) oLeg.AddChild(MakeLegendRow(TextMuted, T("未完赛/退出", "Other"), $"{otherOut} ({FormatPct(otherOut, denom)})"));
            opBody.AddChild(oLeg);
            opBox.AddChild(opBody);
            pieSplit.AddChild(opCard);
        }

        // Character Winrates Table
        PanelContainer charCard = MakeCard();
        VBoxContainer charBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        charBox.AddThemeConstantOverride("separation", 8);
        charCard.AddChild(charBox);
        charBox.AddChild(MakeSectionHeader(T("分角色胜率统计", "Win Rate by Character"), T($"共 {r.CharacterStats.Count} 位角色", $"{r.CharacterStats.Count} characters"), GoldPrimary));

        HBoxContainer chHead = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        chHead.AddThemeConstantOverride("separation", 12);
        Label hChar = MakeLabel(T("角色", "Character"), 12, TextMuted); hChar.CustomMinimumSize = new Vector2(180, 0); chHead.AddChild(hChar);
        Label hRec = MakeLabel(T("战绩明细", "Record"), 12, TextMuted); hRec.CustomMinimumSize = new Vector2(360, 0); chHead.AddChild(hRec);
        Label hRate = MakeLabel(T("胜率", "Win Rate"), 12, TextMuted); hRate.CustomMinimumSize = new Vector2(72, 0); hRate.HorizontalAlignment = HorizontalAlignment.Right; chHead.AddChild(hRate);
        Control hSp = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill }; chHead.AddChild(hSp);
        charBox.AddChild(chHead);
        charBox.AddChild(MakeDivider());

        int idx = 0;
        foreach (CharacterStatRow cr in r.CharacterStats)
        {
            Color chAccent = CharacterAccent(cr.Character);
            PanelContainer rowBox = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            rowBox.AddThemeStyleboxOverride("panel", MakeFlatBox(idx % 2 == 0 ? RowAltBg : CardBg, Colors.Transparent, 0, 6, 10, 7));
            idx++;

            HBoxContainer row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            row.AddThemeConstantOverride("separation", 12);
            rowBox.AddChild(row);

            HBoxContainer nameWrap = new HBoxContainer { CustomMinimumSize = new Vector2(180, 0) };
            nameWrap.AddThemeConstantOverride("separation", 8);
            nameWrap.AddChild(UiTheme.MakeRoundedThumb(NameResolver.GetCharacterIcon(cr.Character), new Vector2(30, 30), 15, chAccent, "•"));
            nameWrap.AddChild(MakeLabel(NameResolver.CharName(cr.Character), 14, TextLight, bold: true));
            row.AddChild(nameWrap);

            Label cntLbl = MakeLabel(
                T($"总 {cr.Total} 局 · 完赛 {cr.Finished} · 胜 {cr.Wins} · 均层 {cr.AvgFloor:0.0}",
                  $"{cr.Total} runs · {cr.Finished} done · {cr.Wins} W · Avg Fl {cr.AvgFloor:0.0}"),
                13, TextSub);
            cntLbl.CustomMinimumSize = new Vector2(360, 0);
            row.AddChild(cntLbl);

            Color rateCol = cr.WinRate >= 0.5 ? WinGreen : (cr.WinRate >= 0.3 ? GoldBright : TextLight);
            Label rateLbl = MakeLabel(FormatPct(cr.Wins, cr.Finished), 14, rateCol, bold: true);
            rateLbl.CustomMinimumSize = new Vector2(72, 0);
            rateLbl.HorizontalAlignment = HorizontalAlignment.Right;
            row.AddChild(rateLbl);

            Control bar = MakeSleekBar(cr.WinRate, chAccent, 9f);
            bar.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            bar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            row.AddChild(bar);
            charBox.AddChild(rowBox);
        }
        _contentBox.AddChild(charCard);

        // Ascension + Teammates Split
        HBoxContainer split = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        split.AddThemeConstantOverride("separation", 12);
        _contentBox.AddChild(split);

        PanelContainer ascCard = MakeCard();
        VBoxContainer ascBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        ascBox.AddThemeConstantOverride("separation", 7);
        ascCard.AddChild(ascBox);
        ascBox.AddChild(MakeSectionHeader(T("分进阶胜率变化", "Win Rate by Ascension"), T("A0 → 高进阶走势", "A0 → High Ascension"), AccentBlue));
        var ascOrdered = r.AscensionStats.OrderBy(a => a.Ascension).ToList();
        if (ascOrdered.Count >= 2)
        {
            var ascPts = ascOrdered.Select(a =>
            {
                double p = a.Finished > 0 ? 100.0 * a.Wins / a.Finished : 0.0;
                return (p, (Color?)(p >= 50.0 ? WinGreen : AccentBlue));
            }).ToList();
            var ascLabels = ascOrdered.Select(a => $"A{a.Ascension}").ToList();
            ascBox.AddChild(UiCharts.MakeLineChart(
                new[] { new LineSeries { Name = "Asc", Color = AccentBlue, FillArea = true, Points = ascPts } },
                ascLabels,
                0, 100,
                new (double, string)[] { (0, "0%"), (50, "50%"), (100, "100%") },
                height: 130f,
                anim: _chartAnim));
        }
        foreach (AscensionStatRow ar in r.AscensionStats)
        {
            double wr = ar.Finished > 0 ? (double)ar.Wins / ar.Finished : 0.0;
            HBoxContainer aRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            aRow.AddThemeConstantOverride("separation", 10);
            Label aLbl = MakeLabel(T($"进阶 {ar.Ascension}", $"A{ar.Ascension}"), 13, TextLight, bold: true);
            aLbl.CustomMinimumSize = new Vector2(68, 0);
            aRow.AddChild(aLbl);

            Control aBar = MakeSleekBar(wr, wr >= 0.5 ? WinGreen : AccentBlue, 8f);
            aBar.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            aBar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            aRow.AddChild(aBar);

            Label aVal = MakeLabel($"{FormatPct(ar.Wins, ar.Finished)} ({ar.Wins}/{ar.Finished})", 13, TextSub);
            aVal.CustomMinimumSize = new Vector2(115, 0);
            aVal.HorizontalAlignment = HorizontalAlignment.Right;
            aRow.AddChild(aVal);
            ascBox.AddChild(aRow);
        }
        split.AddChild(ascCard);

        PanelContainer mateCard = MakeCard();
        VBoxContainer mateBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        mateBox.AddThemeConstantOverride("separation", 7);
        mateCard.AddChild(mateBox);
        mateBox.AddChild(MakeSectionHeader(T("联机队友战绩榜", "Co-op Teammates"), T("按同队场次排序", "By shared runs"), GoldPrimary));
        if (r.TeammateStats.Count == 0)
        {
            mateBox.AddChild(MakeLabel(T("暂无联机队友记录", "No co-op teammate runs yet"), 13, TextMuted));
        }
        else
        {
            int rank = 1;
            foreach (TeammateStatRow tm in r.TeammateStats.Take(15))
            {
                double wr = tm.Finished > 0 ? (double)tm.Wins / tm.Finished : 0.0;
                HBoxContainer mRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                mRow.AddThemeConstantOverride("separation", 8);
                mRow.AddChild(MakeBadgePill($"#{rank++}", rank <= 2 ? GoldBright : TextSub));
                Label mName = MakeLabel(DisplayPlayerNameText(tm.PlayerName), 13, TextLight, bold: true);
                mName.CustomMinimumSize = new Vector2(120, 0);
                mRow.AddChild(mName);

                Control mBar = MakeSleekBar(wr, WinGreen, 8f);
                mBar.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                mBar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
                mRow.AddChild(mBar);

                Label mStat = MakeLabel(T($"{tm.Runs} 局 · {FormatPct(tm.Wins, tm.Finished)}", $"{tm.Runs}R · {FormatPct(tm.Wins, tm.Finished)}"), 12, TextSub);
                mStat.CustomMinimumSize = new Vector2(100, 0);
                mStat.HorizontalAlignment = HorizontalAlignment.Right;
                mRow.AddChild(mStat);

                if (tm.Carries > 0)
                {
                    mRow.AddChild(MakeBadgePill(T($"凯瑞 {tm.Carries}", $"MVP {tm.Carries}"), GoldPrimary));
                }
                mateBox.AddChild(mRow);
            }
        }
        split.AddChild(mateCard);
    }

    // ------------------------------------------------------------------
    // Tab 3: Card Pick Rates
    // ------------------------------------------------------------------

    private void RenderCardPicksTab(AggregatedReport r)
    {
        // Filter Card
        PanelContainer filterCard = MakeCard(padH: 16, padV: 12);
        VBoxContainer filterWrap = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        filterWrap.AddThemeConstantOverride("separation", 10);
        filterCard.AddChild(filterWrap);

        HBoxContainer topBar = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        topBar.AddThemeConstantOverride("separation", 10);
        Panel stick = MakeAccentStick(4, 16, GoldPrimary);
        stick.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        topBar.AddChild(stick);
        topBar.AddChild(MakeLabel(T("角色筛选", "Character Filter"), 14, TextLight, bold: true));

        Control spacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        topBar.AddChild(spacer);

        Button scopeBtn = MakeHeaderButton(
            T("分类: ", "Pool: ") + (_cardScopeMode switch
            {
                1 => T("仅看本职业", "Class Only"),
                2 => T("仅看其他牌", "Other Only"),
                _ => T("两类分看", "Split View"),
            }),
            () =>
            {
                _cardScopeMode = (_cardScopeMode + 1) % 3;
                Render();
            });
        topBar.AddChild(scopeBtn);

        Button sortBtn = MakeHeaderButton(
            T("排序: ", "Sort: ") + (_filter.CardSort switch
            {
                CardSortMode.PickRateDesc => T("抓取率 ↓", "Pick Rate ↓"),
                CardSortMode.PickRateAsc => T("抓取率 ↑", "Pick Rate ↑"),
                _ => T("出现次数 ↓", "Offered ↓"),
            }),
            () =>
            {
                _filter.CardSort = (CardSortMode)(((int)_filter.CardSort + 1) % 3);
                Render();
            });
        topBar.AddChild(sortBtn);
        filterWrap.AddChild(topBar);

        HFlowContainer charFlow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        charFlow.AddThemeConstantOverride("h_separation", 8);
        charFlow.AddThemeConstantOverride("v_separation", 6);

        charFlow.AddChild(MakeFilterChip(T("全部角色", "All Characters"), GoldPrimary, _cardPicksCharacter == "ALL", () =>
        {
            _cardPicksCharacter = "ALL";
            Render();
        }));
        foreach (string ch in r.AvailableCharacters.Take(30))
        {
            string cap = ch;
            bool sel = string.Equals(_cardPicksCharacter, cap, StringComparison.OrdinalIgnoreCase);
            charFlow.AddChild(MakeFilterChip(NameResolver.CharName(cap), CharacterAccent(cap), sel, () =>
            {
                _cardPicksCharacter = cap;
                Render();
            }));
        }
        filterWrap.AddChild(charFlow);
        _contentBox!.AddChild(filterCard);

        bool allChars = _cardPicksCharacter == "ALL";
        List<CardStatRow> primaryCards;
        List<CardStatRow> otherCards;
        if (allChars)
        {
            primaryCards = r.CardStats.Where(c => NameResolver.IsAnyCharacterCard(c.CardId)).ToList();
            otherCards = r.CardStats.Where(c => !NameResolver.IsAnyCharacterCard(c.CardId)).ToList();
        }
        else
        {
            primaryCards = r.CardStats.Where(c => NameResolver.IsCardOwnedByCharacter(c.CardId, _cardPicksCharacter)).ToList();
            otherCards = r.CardStats.Where(c => !NameResolver.IsCardOwnedByCharacter(c.CardId, _cardPicksCharacter)).ToList();
        }

        // Pick-Rate Summary & Top Upgrade / Remove Chips
        PanelContainer summaryCard = MakeCard();
        VBoxContainer sv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        sv.AddThemeConstantOverride("separation", 10);
        summaryCard.AddChild(sv);

        HBoxContainer sumSplit = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        sumSplit.AddThemeConstantOverride("separation", 18);

        int pickedEvents = Math.Max(0, r.CardChoiceEvents - r.CardSkippedEvents);
        sumSplit.AddChild(UiCharts.MakePieChart(
            new (Color, double)[] { (WinGreen, pickedEvents), (AccentBlue, r.CardSkippedEvents) },
            FormatPct(pickedEvents, r.CardChoiceEvents),
            T("选牌率", "Pick %"),
            diameter: 112f,
            filledPie: false,
            ringThickness: 14f,
            anim: _chartAnim));

        GridContainer cTiles = new GridContainer { Columns = 4, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        cTiles.AddThemeConstantOverride("h_separation", 10);
        cTiles.AddChild(MakeStatTile(T("选牌决策总次数", "Card Reward Picks"), $"{r.CardChoiceEvents:N0}", GoldBright));
        cTiles.AddChild(MakeStatTile(T("跳过选牌次数", "Skipped"), $"{r.CardSkippedEvents:N0}", AccentBlue));
        cTiles.AddChild(MakeStatTile(T("总跳牌率", "Skip Rate"), FormatPct(r.CardSkippedEvents, r.CardChoiceEvents), WinGreen));
        cTiles.AddChild(MakeStatTile(
            allChars ? T("职业 / 非职业牌", "Class / Non-Class") : T("本职业 / 其他牌", "Class / Other"),
            $"{primaryCards.Count} / {otherCards.Count}",
            GoldPrimary,
            T($"共 {r.CardStats.Count} 张", $"{r.CardStats.Count} cards total")));
        sumSplit.AddChild(cTiles);
        sv.AddChild(sumSplit);

        if (r.TopUpgradedCards.Count > 0)
        {
            HBoxContainer upRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            upRow.AddThemeConstantOverride("separation", 10);
            Label upLbl = MakeLabel(T("最常升级前8", "Top Upgraded"), 13, AccentAmber, bold: true);
            upLbl.CustomMinimumSize = new Vector2(104, 0);
            upLbl.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            upRow.AddChild(upLbl);

            HFlowContainer upFlow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            upFlow.AddThemeConstantOverride("h_separation", 6);
            upFlow.AddThemeConstantOverride("v_separation", 6);
            foreach (NameCountRow x in r.TopUpgradedCards.Take(8))
            {
                upFlow.AddChild(MakeBadgePill($"{NameResolver.CardName(x.Name)} ×{x.Count}", AccentAmber));
            }
            upRow.AddChild(upFlow);
            sv.AddChild(upRow);
        }
        if (r.TopRemovedCards.Count > 0)
        {
            HBoxContainer rmRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            rmRow.AddThemeConstantOverride("separation", 10);
            Label rmLbl = MakeLabel(T("最常移除前8", "Top Removed"), 13, LossRed, bold: true);
            rmLbl.CustomMinimumSize = new Vector2(104, 0);
            rmLbl.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            rmRow.AddChild(rmLbl);

            HFlowContainer rmFlow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            rmFlow.AddThemeConstantOverride("h_separation", 6);
            rmFlow.AddThemeConstantOverride("v_separation", 6);
            foreach (NameCountRow x in r.TopRemovedCards.Take(8))
            {
                rmFlow.AddChild(MakeBadgePill($"{NameResolver.CardName(x.Name)} ×{x.Count}", LossRed));
            }
            rmRow.AddChild(rmFlow);
            sv.AddChild(rmRow);
        }
        _contentBox.AddChild(summaryCard);

        string primaryTitle = allChars
            ? T("各职业专属卡牌", "Character Class Cards")
            : T($"{NameResolver.CharName(_filter.Character)} · 本职业卡牌", $"{NameResolver.CharName(_filter.Character)} · Class Cards");
        Color primaryAccent = allChars ? AccentBlue : CharacterAccent(_filter.Character);
        string otherTitle = allChars
            ? T("无色 / 事件 / 其他卡牌", "Colorless / Event / Special Cards")
            : T("其他卡牌（无色 / 跨职业 / 特殊）", "Other Cards (Colorless / Cross-Class / Special)");

        if (_cardScopeMode is 0 or 1)
        {
            RenderCardStatsSection(primaryTitle, primaryCards, primaryAccent, showOriginBadge: allChars, maxRows: _cardScopeMode == 1 ? 150 : 100);
        }
        if (_cardScopeMode is 0 or 2)
        {
            RenderCardStatsSection(otherTitle, otherCards, GoldPrimary, showOriginBadge: true, maxRows: _cardScopeMode == 2 ? 150 : 80);
        }
    }

    private void RenderCardStatsSection(
        string title,
        IReadOnlyList<CardStatRow> cards,
        Color accent,
        bool showOriginBadge,
        int maxRows)
    {
        PanelContainer tblCard = MakeCard(accentTop: accent);
        VBoxContainer tv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        tv.AddThemeConstantOverride("separation", 6);
        tblCard.AddChild(tv);
        string sub = cards.Count > maxRows
            ? T($"共 {cards.Count} 张牌 · 显示前 {maxRows} 项", $"{cards.Count} cards · top {maxRows}")
            : T($"共 {cards.Count} 张牌", $"{cards.Count} cards");
        tv.AddChild(MakeSectionHeader(title, sub, accent));

        if (cards.Count == 0)
        {
            tv.AddChild(MakeLabel(T("暂无此类选牌记录", "No card picks recorded in this category"), 13, TextMuted));
        }
        else
        {
            HBoxContainer tHead = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            tHead.AddThemeConstantOverride("separation", 10);
            Label h1 = MakeLabel(T("卡牌名称", "Card"), 12, TextMuted);
            h1.CustomMinimumSize = new Vector2(showOriginBadge ? 190 : 240, 0);
            tHead.AddChild(h1);
            if (showOriginBadge)
            {
                Label ho = MakeLabel(T("来源", "Origin"), 12, TextMuted);
                ho.CustomMinimumSize = new Vector2(104, 0);
                tHead.AddChild(ho);
            }
            Label h2 = MakeLabel(T("抓取 / 出现", "Picked / Off."), 12, TextMuted);
            h2.CustomMinimumSize = new Vector2(105, 0);
            tHead.AddChild(h2);
            Label h3 = MakeLabel(T("抓取率", "Pick Rate"), 12, TextMuted);
            h3.CustomMinimumSize = new Vector2(72, 0);
            h3.HorizontalAlignment = HorizontalAlignment.Right;
            tHead.AddChild(h3);
            Control hSp = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            tHead.AddChild(hSp);
            tv.AddChild(tHead);
            tv.AddChild(MakeDivider());

            int cIdx = 0;
            foreach (CardStatRow c in cards.Take(maxRows))
            {
                // Calm tiered gradient colors with vivid visible progress bar
                Color barColor = c.PickRate >= 0.60 ? GoldBright
                    : c.PickRate >= 0.35 ? WinGreen
                    : c.PickRate >= 0.15 ? AccentBlue
                    : TextMuted;
                PanelContainer rowPanel = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                rowPanel.AddThemeStyleboxOverride("panel", MakeFlatBox(cIdx % 2 == 0 ? RowAltBg : CardBg, Colors.Transparent, 0, 8, 10, 6));
                cIdx++;

                HBoxContainer row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                row.AddThemeConstantOverride("separation", 12);
                rowPanel.AddChild(row);

                // Crisp large 64x48 card portrait (full brightness, no murky mask)
                row.AddChild(UiTheme.MakeRoundedThumb(NameResolver.GetCardPortrait(c.CardId), new Vector2(64, 48), 6, barColor, "◆"));

                Label nLbl = MakeLabel(NameResolver.CardName(c.CardId), 14, TextLight, bold: c.PickRate >= 0.60);
                nLbl.CustomMinimumSize = new Vector2(showOriginBadge ? 124 : 174, 0);
                row.AddChild(nLbl);

                AttachCardHover(rowPanel, c.CardId, T($"抓取 {c.Picked} / 出现 {c.Offered} ({100.0 * c.PickRate:0.0}%)", $"Picked {c.Picked} / {c.Offered} ({100.0 * c.PickRate:0.0}%)"));

                if (showOriginBadge)
                {
                    var origin = NameResolver.GetCardOrigin(c.CardId);
                    Color origCol = origin.PoolKind switch
                    {
                        "CHARACTER" => CharacterAccent(origin.OwnerCharId),
                        "COLORLESS" => TextSub,
                        "EVENT" or "QUEST" => AccentPurple,
                        "CURSE" or "STATUS" => LossRed,
                        _ => TextMuted,
                    };
                    HBoxContainer origWrap = new HBoxContainer { CustomMinimumSize = new Vector2(104, 0) };
                    PanelContainer pill = MakeBadgePill(origin.Label, origCol);
                    pill.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
                    origWrap.AddChild(pill);
                    row.AddChild(origWrap);
                }

                Label cntLbl = MakeLabel($"{c.Picked} / {c.Offered}", 13, TextSub);
                cntLbl.CustomMinimumSize = new Vector2(105, 0);
                row.AddChild(cntLbl);

                Label pctLbl = MakeLabel($"{100.0 * c.PickRate:0.0}%", 13, barColor, bold: true);
                pctLbl.CustomMinimumSize = new Vector2(72, 0);
                pctLbl.HorizontalAlignment = HorizontalAlignment.Right;
                row.AddChild(pctLbl);

                Control bar = MakeSleekBar(c.PickRate, barColor, 8f);
                bar.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                bar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
                row.AddChild(bar);
                tv.AddChild(rowPanel);
            }
        }
        _contentBox!.AddChild(tblCard);
    }

    // ------------------------------------------------------------------
    // Tab 4: Playstyle & Macro Habits
    // ------------------------------------------------------------------

    private void RenderPlaystyleTab(AggregatedReport r)
    {
        // Dedicated per-tab character filter bar (isolated just like Card Picks & History)
        PanelContainer filterCard = UiTheme.MakeGlassCard(padH: 16, padV: 10);
        VBoxContainer filterWrap = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        filterWrap.AddThemeConstantOverride("separation", 8);
        filterCard.AddChild(filterWrap);

        HBoxContainer filterHeader = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        filterHeader.AddThemeConstantOverride("separation", 10);
        Panel fStick = MakeAccentStick(4, 16, GoldPrimary);
        fStick.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        filterHeader.AddChild(fStick);
        filterHeader.AddChild(MakeLabel(T("按角色筛选", "Filter by Character"), 14, TextLight, bold: true));
        filterHeader.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        if (_playstyleCharacter != "ALL")
        {
            filterHeader.AddChild(MakeHeaderButton(T("显示全部角色", "Show All"), () =>
            {
                _playstyleCharacter = "ALL";
                Render();
            }));
        }
        filterWrap.AddChild(filterHeader);

        HFlowContainer charFlow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        charFlow.AddThemeConstantOverride("h_separation", 8);
        charFlow.AddThemeConstantOverride("v_separation", 6);
        charFlow.AddChild(MakeFilterChip(T("全部角色", "All Characters"), GoldPrimary, _playstyleCharacter == "ALL", () =>
        {
            _playstyleCharacter = "ALL";
            Render();
        }));
        foreach (string ch in r.AvailableCharacters.Take(30))
        {
            string cap = ch;
            bool sel = string.Equals(_playstyleCharacter, cap, StringComparison.OrdinalIgnoreCase);
            charFlow.AddChild(MakeFilterChip(NameResolver.CharName(cap), CharacterAccent(cap), sel, () =>
            {
                _playstyleCharacter = cap;
                Render();
            }));
        }
        filterWrap.AddChild(charFlow);
        _contentBox!.AddChild(filterCard);

        // Row 1: 3 equal-width balanced Bento cards (ZERO empty black voids!)
        HBoxContainer row1 = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row1.AddThemeConstantOverride("separation", 14);
        _contentBox.AddChild(row1);

        // 1A. Campfire Habits Donut Card
        PanelContainer restCard = UiTheme.MakeGlassCard(padH: 18, padV: 16);
        restCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        VBoxContainer rv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rv.AddThemeConstantOverride("separation", 12);
        restCard.AddChild(rv);
        rv.AddChild(MakeSectionHeader(
            T("火堆选择习惯", "Campfire Habits"),
            T($"休息均血 {r.AvgHealHpPct:0.0}%", $"Avg HP {r.AvgHealHpPct:0.0}%"),
            AccentAmber));
        int totalRest = r.RestSmithCount + r.RestHealCount + r.RestOtherCount;
        if (totalRest == 0)
        {
            rv.AddChild(MakeLabel(T("暂无火堆记录", "No campfire choices"), 13, TextMuted));
        }
        else
        {
            HBoxContainer rBody = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            rBody.AddThemeConstantOverride("separation", 16);
            string smithPct = FormatPct(r.RestSmithCount, totalRest);
            rBody.AddChild(UiCharts.MakePieChart(
                new (Color, double)[]
                {
                    (GoldBright, r.RestSmithCount),
                    (WinGreen, r.RestHealCount),
                    (AccentBlue, r.RestOtherCount),
                },
                smithPct,
                T("锻造比例", "Smith"),
                diameter: 128f,
                filledPie: false,
                ringThickness: 17f,
                anim: _chartAnim));

            VBoxContainer rLeg = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            rLeg.AddThemeConstantOverride("separation", 9);
            rLeg.AddChild(MakeLegendRow(GoldBright, T("锻造 (升级)", "Smith"), $"{r.RestSmithCount:N0} ({smithPct})"));
            rLeg.AddChild(MakeLegendRow(WinGreen, T("休息 (回血)", "Rest"), $"{r.RestHealCount:N0} ({FormatPct(r.RestHealCount, totalRest)})"));
            if (r.RestOtherCount > 0)
            {
                rLeg.AddChild(MakeLegendRow(AccentBlue, T("其他选项", "Other"), $"{r.RestOtherCount:N0} ({FormatPct(r.RestOtherCount, totalRest)})"));
            }
            rBody.AddChild(rLeg);
            rv.AddChild(rBody);
        }
        row1.AddChild(restCard);

        // 1B. Shop Spending Donut Card
        PanelContainer shopCard = UiTheme.MakeGlassCard(padH: 18, padV: 16);
        shopCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        VBoxContainer shv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        shv.AddThemeConstantOverride("separation", 12);
        shopCard.AddChild(shv);
        int totalShop = r.ShopBuyCounts.Sum(x => x.Count);
        shv.AddChild(MakeSectionHeader(
            T("商店消费结构", "Shop Spending"),
            T($"共 {totalShop:N0} 次", $"{totalShop:N0} buys"),
            GoldPrimary));
        if (totalShop == 0)
        {
            shv.AddChild(MakeLabel(T("暂无商店购买记录", "No shop purchases"), 13, TextMuted));
        }
        else
        {
            List<(Color Color, double Value)> shopSlices = new();
            VBoxContainer sLeg = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            sLeg.AddThemeConstantOverride("separation", 8);
            foreach (NameCountRow sb in r.ShopBuyCounts.Take(4))
            {
                Color c = sb.Name.Equals("Relic", StringComparison.OrdinalIgnoreCase) ? GoldBright
                    : sb.Name.Equals("Potion", StringComparison.OrdinalIgnoreCase) ? WinGreen
                    : sb.Name.Equals("Removal", StringComparison.OrdinalIgnoreCase) ? LossRed
                    : AccentBlue;
                shopSlices.Add((c, sb.Count));
                sLeg.AddChild(MakeLegendRow(c, NameResolver.ShopKindName(sb.Name), $"{sb.Count:N0} ({FormatPct(sb.Count, totalShop)})"));
            }
            HBoxContainer sBody = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            sBody.AddThemeConstantOverride("separation", 16);
            sBody.AddChild(UiCharts.MakePieChart(shopSlices, $"{totalShop:N0}", T("总购买", "Total"), diameter: 128f, filledPie: false, ringThickness: 17f, anim: _chartAnim));
            sBody.AddChild(sLeg);
            shv.AddChild(sBody);
        }
        row1.AddChild(shopCard);

        // 1C. Combat Card Play Mix (Segmented Bar + 3 Mini KPIs)
        PanelContainer cbtCard = UiTheme.MakeGlassCard(padH: 18, padV: 16);
        cbtCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        VBoxContainer cbv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        cbv.AddThemeConstantOverride("separation", 14);
        cbtCard.AddChild(cbv);
        cbv.AddChild(MakeSectionHeader(
            T("战斗出牌构成", "Combat Card Mix"),
            r.TotalCardsPlayed > 0
                ? T($"实时 {r.CombatStatsRunCount} 局 · {r.TotalCardsPlayed:N0} 张", $"{r.CombatStatsRunCount} live · {r.TotalCardsPlayed:N0}")
                : T("实时录制积累", "Live runs"),
            AccentPurple));
        if (r.TotalCardsPlayed == 0)
        {
            cbv.AddChild(MakeLabel(
                T("当前筛选角色暂无实时战斗记录（原生存档不含出牌明细，用该角色开局后自动累计）。",
                  "No live combat breakdown for this character yet (play a run to start recording)."),
                13, TextMuted, wrap: true));
        }
        else
        {
            HBoxContainer cBody = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            cBody.AddThemeConstantOverride("separation", 16);
            cBody.AddChild(UiCharts.MakePieChart(
                new (Color, double)[]
                {
                    (LossRed, r.TotalAttacksPlayed),
                    (AccentBlue, r.TotalSkillsPlayed),
                    (GoldBright, r.TotalPowersPlayed),
                },
                "",
                "",
                diameter: 128f,
                filledPie: true,
                anim: _chartAnim));

            VBoxContainer cLeg = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            cLeg.AddThemeConstantOverride("separation", 9);
            cLeg.AddChild(MakeLegendRow(LossRed, T("攻击牌", "Attacks"), $"{r.TotalAttacksPlayed:N0} ({FormatPct(r.TotalAttacksPlayed, r.TotalCardsPlayed)})"));
            cLeg.AddChild(MakeLegendRow(AccentBlue, T("技能牌", "Skills"), $"{r.TotalSkillsPlayed:N0} ({FormatPct(r.TotalSkillsPlayed, r.TotalCardsPlayed)})"));
            cLeg.AddChild(MakeLegendRow(GoldBright, T("能力牌", "Powers"), $"{r.TotalPowersPlayed:N0} ({FormatPct(r.TotalPowersPlayed, r.TotalCardsPlayed)})"));
            cBody.AddChild(cLeg);
            cbv.AddChild(cBody);

            cbv.AddChild(MakeLabel(
                T("注：原生 .run 存档不含逐牌明细，此卡统计安装本模组后的实时录制局。",
                  "Note: Native .run saves lack card-play counts; tracks live recorded runs only."),
                11, TextMuted, wrap: true));
        }
        row1.AddChild(cbtCard);

        // Row 2: Balanced 2-Column Content Cards (Map Pathing with Icons | Top 8 Damage Cards with Portraits)
        HBoxContainer row2 = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row2.AddThemeConstantOverride("separation", 14);
        _contentBox.AddChild(row2);

        // 2A. Map Pathing Card with Vector Room Icons
        PanelContainer mapCard = UiTheme.MakeGlassCard(padH: 18, padV: 16);
        mapCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        VBoxContainer mv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        mv.AddThemeConstantOverride("separation", 10);
        mapCard.AddChild(mv);
        int totalRooms = r.MapRoomCounts.Sum(x => x.Count);
        mv.AddChild(MakeSectionHeader(T("地图路线倾向", "Map Pathing"), T($"共 {totalRooms:N0} 层记录", $"{totalRooms:N0} rooms"), AccentBlue));
        if (totalRooms == 0)
        {
            mv.AddChild(MakeLabel(T("暂无路线记录", "No map rooms recorded"), 13, TextMuted));
        }
        else
        {
            var mapSlices = r.MapRoomCounts.Select(mr => (RoomAccent(mr.Name), (double)mr.Count)).ToList();
            HBoxContainer mapBody = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            mapBody.AddThemeConstantOverride("separation", 18);
            mapBody.AddChild(UiCharts.MakePieChart(mapSlices, "", "", diameter: 148f, filledPie: true, anim: _chartAnim));

            VBoxContainer mapList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            mapList.AddThemeConstantOverride("separation", 9);
            foreach (NameCountRow mr in r.MapRoomCounts)
            {
                Color rc = RoomAccent(mr.Name);
                HBoxContainer mRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                mRow.AddThemeConstantOverride("separation", 8);
                mRow.AddChild(UiCharts.MakeRoomIcon(mr.Name, rc, 18f));
                Label rn = MakeLabel(NameResolver.RoomName(mr.Name), 13, TextLight);
                rn.CustomMinimumSize = new Vector2(74, 0);
                mRow.AddChild(rn);
                mRow.AddChild(UiCharts.MakeGradientBar((double)mr.Count / totalRooms, UiTheme.Tint(rc, 0.56f, TrackBg), rc, 10f, anim: _chartAnim));
                Label rvLbl = MakeLabel($"{mr.Count:N0} ({FormatPct(mr.Count, totalRooms)})", 12, TextSub);
                rvLbl.CustomMinimumSize = new Vector2(96, 0);
                rvLbl.HorizontalAlignment = HorizontalAlignment.Right;
                mRow.AddChild(rvLbl);
                mapList.AddChild(mRow);
            }
            mapBody.AddChild(mapList);
            mv.AddChild(mapBody);
        }
        row2.AddChild(mapCard);

        // 2B. Top 8 Damage Cards with Native STS2 Card Portraits
        PanelContainer dmgCard = UiTheme.MakeGlassCard(padH: 18, padV: 16);
        dmgCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        VBoxContainer dv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        dv.AddThemeConstantOverride("separation", 8);
        dmgCard.AddChild(dv);
        dv.AddChild(MakeSectionHeader(
            T("王牌单卡 TOP 8", "Top 8 Damage Cards"),
            r.TopDamageCards.Count > 0 ? T($"累计伤害排行 · {r.CombatStatsRunCount} 局", $"Total dmg · {r.CombatStatsRunCount} runs") : T("实时录制积累", "Live runs"),
            GoldPrimary));
        if (r.TopDamageCards.Count == 0)
        {
            dv.AddChild(MakeLabel(
                T("当前筛选角色暂无王牌单卡数据，开始一局实时战斗后会自动收录。",
                  "No top damage cards yet for this character."),
                13, TextMuted, wrap: true));
        }
        else
        {
            int maxCardDmg = Math.Max(1, r.TopDamageCards[0].Count);
            int rk = 1;
            foreach (NameCountRow dc in r.TopDamageCards.Take(8))
            {
                Color endCol = rk <= 3 ? GoldBright : AccentAmber;
                Color startCol = UiTheme.Tint(endCol, 0.52f, TrackBg);
                PanelContainer dWrap = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                dWrap.AddThemeStyleboxOverride("panel", MakeFlatBox(RowAltBg, Colors.Transparent, 0, 8, 8, 4));
                HBoxContainer dRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                dRow.AddThemeConstantOverride("separation", 10);
                dWrap.AddChild(dRow);

                Label rkLbl = MakeLabel($"#{rk}", 12, rk <= 3 ? GoldBright : TextMuted, bold: rk <= 3);
                rkLbl.CustomMinimumSize = new Vector2(24, 0);
                dRow.AddChild(rkLbl);

                dRow.AddChild(UiTheme.MakeRoundedThumb(NameResolver.GetCardPortrait(dc.Name), new Vector2(60, 44), 6, endCol, "⚔"));

                Label dn = MakeLabel(NameResolver.CardName(dc.Name), 13, TextLight, bold: rk <= 3);
                dn.CustomMinimumSize = new Vector2(112, 0);
                dRow.AddChild(dn);

                dRow.AddChild(UiCharts.MakeGradientBar((double)dc.Count / maxCardDmg, startCol, endCol, 10f, anim: _chartAnim));

                Label dvLbl = MakeLabel(T($"{dc.Count:N0} 伤", $"{dc.Count:N0}"), 12, rk <= 3 ? GoldBright : TextSub, bold: rk <= 3);
                dvLbl.CustomMinimumSize = new Vector2(78, 0);
                dvLbl.HorizontalAlignment = HorizontalAlignment.Right;
                dRow.AddChild(dvLbl);

                AttachCardHover(dWrap, dc.Name, T($"累计造成伤害 {dc.Count:N0}", $"Total damage {dc.Count:N0}"));
                dv.AddChild(dWrap);
                rk++;
            }
        }
        row2.AddChild(dmgCard);
    }

    private static HBoxContainer MakeLegendRow(Color swatch, string label, string valueText)
    {
        HBoxContainer row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 8);
        Panel dot = MakeAccentStick(10, 10, swatch, radius: 5);
        dot.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(dot);
        Label l = MakeLabel(label, 12, TextLight);
        l.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(l);
        Label v = MakeLabel(valueText, 12, TextSub, bold: true);
        v.HorizontalAlignment = HorizontalAlignment.Right;
        row.AddChild(v);
        return row;
    }

    // ------------------------------------------------------------------
    // Tab 5: History
    // ------------------------------------------------------------------

    private void RenderHistoryTab(AggregatedReport r)
    {
        // Dedicated per-tab character filter bar
        PanelContainer filterCard = MakeCard(padH: 16, padV: 10);
        VBoxContainer filterWrap = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        filterWrap.AddThemeConstantOverride("separation", 8);
        filterCard.AddChild(filterWrap);

        HBoxContainer filterHeader = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        filterHeader.AddThemeConstantOverride("separation", 10);
        Panel stick = MakeAccentStick(4, 16, GoldPrimary);
        stick.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        filterHeader.AddChild(stick);
        filterHeader.AddChild(MakeLabel(T("按角色筛选", "Filter by Character"), 14, TextLight, bold: true));
        Control headerSpacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        filterHeader.AddChild(headerSpacer);
        if (_historyCharacter != "ALL")
        {
            filterHeader.AddChild(MakeHeaderButton(T("显示全部角色", "Show All"), () =>
            {
                _historyCharacter = "ALL";
                Render();
            }));
        }
        filterWrap.AddChild(filterHeader);

        HFlowContainer charFlow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        charFlow.AddThemeConstantOverride("h_separation", 8);
        charFlow.AddThemeConstantOverride("v_separation", 6);
        charFlow.AddChild(MakeFilterChip(T("全部角色", "All Characters"), GoldPrimary, _historyCharacter == "ALL", () =>
        {
            _historyCharacter = "ALL";
            Render();
        }));
        foreach (string ch in r.AvailableCharacters.Take(30))
        {
            string cap = ch;
            bool sel = string.Equals(_historyCharacter, cap, StringComparison.OrdinalIgnoreCase);
            charFlow.AddChild(MakeFilterChip(NameResolver.CharName(cap), CharacterAccent(cap), sel, () =>
            {
                _historyCharacter = cap;
                Render();
            }));
        }
        filterWrap.AddChild(charFlow);
        _contentBox!.AddChild(filterCard);

        if (r.Runs.Count == 0)
        {
            PanelContainer empty = MakeCard(accentLeft: AccentAmber);
            empty.AddChild(MakeLabel(T("当前筛选条件下暂无历史对局。", "No runs match the current filters."), 15, TextSub, wrap: true));
            _contentBox!.AddChild(empty);
            return;
        }
        _contentBox!.AddChild(MakeSectionHeader(
            T("历史对局档案", "Run History"),
            T($"共 {r.Runs.Count} 局 · 显示最新 100 局 · 点击任意条目查看复盘",
              $"{r.Runs.Count} runs · latest 100 · click any run to inspect"),
            GoldPrimary));

        foreach (WhoCarriedSummary run in r.Runs.Take(100))
        {
            PlayerRunStats? me = run.GetLocalPlayer();
            PlayerRunStats? mvp = run.GetMvpPlayer();
            string charId = me?.Character ?? "UNKNOWN";
            Color chColor = CharacterAccent(charId);
            Color outColor = OutcomeColor(run.Outcome);
            WhoCarriedSummary captured = run;

            Button rowBtn = new Button
            {
                CustomMinimumSize = new Vector2(0, 44),
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseDefaultCursorShape = Control.CursorShape.PointingHand,
            };
            StyleBoxFlat normalBox = UiTheme.MakeFlatBox(CardBg, SubtleBorder, 1, 10, 0, 0);
            StyleBoxFlat hoverBox = UiTheme.MakeFlatBox(CardBgElevated, GoldBorder, 1, 10, 0, 0, shadowSize: 8, shadowColor: new Color(0f, 0f, 0f, 0.25f));

            rowBtn.AddThemeStyleboxOverride("normal", normalBox);
            rowBtn.AddThemeStyleboxOverride("hover", hoverBox);
            rowBtn.AddThemeStyleboxOverride("pressed", hoverBox);
            rowBtn.AddThemeStyleboxOverride("focus", EmptyFocusBox);
            rowBtn.Pressed += () => Open(TabKind.CurrentRun, captured);

            MarginContainer pad = new MarginContainer
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            pad.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            pad.AddThemeConstantOverride("margin_left", 10);
            pad.AddThemeConstantOverride("margin_right", 14);
            pad.AddThemeConstantOverride("margin_top", 6);
            pad.AddThemeConstantOverride("margin_bottom", 6);
            rowBtn.AddChild(pad);

            HBoxContainer row = new HBoxContainer
            {
                MouseFilter = Control.MouseFilterEnum.Ignore,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            };
            row.AddThemeConstantOverride("separation", 10);
            pad.AddChild(row);

            Panel stripe = MakeAccentStick(4, 24, outColor, radius: 2);
            stripe.MouseFilter = Control.MouseFilterEnum.Ignore;
            stripe.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            row.AddChild(stripe);

            PanelContainer outPill = MakeBadgePill(OutcomeLabel(run.Outcome), outColor, strong: true);
            outPill.CustomMinimumSize = new Vector2(Labels.Chinese ? 60 : 86, 0);
            outPill.MouseFilter = Control.MouseFilterEnum.Ignore;
            SetChildrenIgnoreMouse(outPill);
            row.AddChild(outPill);

            PanelContainer modePill = MakeBadgePill(
                T(run.IsMultiplayer ? $"联机 {run.Players.Count}人" : "单人",
                  run.IsMultiplayer ? $"Co-op {run.Players.Count}P" : "Solo"),
                AccentBlue);
            modePill.MouseFilter = Control.MouseFilterEnum.Ignore;
            SetChildrenIgnoreMouse(modePill);
            row.AddChild(modePill);

            PanelContainer modPill = MakeBadgePill(
                T(run.HasModdedContent ? "模组" : "原版", run.HasModdedContent ? "Mod" : "Vanilla"),
                run.HasModdedContent ? AccentAmber : WinGreen);
            modPill.MouseFilter = Control.MouseFilterEnum.Ignore;
            SetChildrenIgnoreMouse(modPill);
            row.AddChild(modPill);

            row.AddChild(UiTheme.MakeRoundedThumb(NameResolver.GetCharacterIcon(charId), new Vector2(30, 30), 15, chColor, "•"));
            Label chLbl = MakeLabel(NameResolver.CharName(charId), 14, chColor, bold: true);
            chLbl.CustomMinimumSize = new Vector2(124, 0);
            chLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
            row.AddChild(chLbl);

            Label ascLbl = MakeLabel(T($"进阶 {run.Ascension}", $"A{run.Ascension}"), 13, TextLight);
            ascLbl.CustomMinimumSize = new Vector2(68, 0);
            ascLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
            row.AddChild(ascLbl);

            Label flLbl = MakeLabel(T($"第 {run.Floor} 层", $"Floor {run.Floor}"), 13, TextSub);
            flLbl.CustomMinimumSize = new Vector2(72, 0);
            flLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
            row.AddChild(flLbl);

            if (run.HasCombatStats && mvp != null && mvp.TotalDamage > 0)
            {
                Label mvpLbl = MakeLabel(
                    T($"凯瑞: {DisplayPlayerName(mvp)} ({mvp.TotalDamage:N0})",
                      $"MVP: {DisplayPlayerName(mvp)} ({mvp.TotalDamage:N0})"),
                    13, GoldPrimary);
                mvpLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
                row.AddChild(mvpLbl);
            }

            Control sp = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
            row.AddChild(sp);

            Label dtLbl = MakeLabel(ShortDate(run.StartedAt), 12, TextMuted);
            dtLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
            row.AddChild(dtLbl);

            Label arrowLbl = MakeLabel(T("详情 ›", "Details ›"), 13, GoldBright, bold: true);
            arrowLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
            row.AddChild(arrowLbl);

            _contentBox.AddChild(rowBtn);
        }
    }

    // ------------------------------------------------------------------
    // Reusable UI Primitives & Semantic Helpers
    // ------------------------------------------------------------------

    private PanelContainer MakeKpiCard(string title, string bigVal, string sub, Color accent)
    {
        PanelContainer card = MakeCard(accentTop: accent, bg: CardBg, padH: 16, padV: 14);
        VBoxContainer v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        v.AddThemeConstantOverride("separation", 5);
        card.AddChild(v);
        v.AddChild(MakeLabel(title, 12, TextSub));
        v.AddChild(MakeLabel(bigVal, 26, accent, bold: true));
        v.AddChild(MakeLabel(sub, 12, TextMuted));
        return card;
    }

    private static PanelContainer MakeStatTile(string label, string value, Color valueColor, string? sub = null)
    {
        PanelContainer tile = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        tile.AddThemeStyleboxOverride("panel", MakeFlatBox(CardBgElevated, SubtleBorder, 1, 7, 10, 8));
        VBoxContainer v = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        v.AddThemeConstantOverride("separation", 2);
        tile.AddChild(v);
        v.AddChild(MakeLabel(label, 11, TextSub));
        v.AddChild(MakeLabel(value, 17, valueColor, bold: true));
        if (!string.IsNullOrEmpty(sub))
        {
            v.AddChild(MakeLabel(sub, 11, TextMuted));
        }
        return tile;
    }

    private static HBoxContainer MakeSectionHeader(string title, string? subtitle, Color accent)
    {
        HBoxContainer row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 8);
        Panel bar = MakeAccentStick(4, 16, accent);
        bar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(bar);
        row.AddChild(MakeLabel(title, 15, TextLight, bold: true));
        if (!string.IsNullOrEmpty(subtitle))
        {
            Control sp = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            row.AddChild(sp);
            row.AddChild(MakeLabel(subtitle, 12, TextMuted));
        }
        return row;
    }

    private HBoxContainer MakeLabeledBarRow(string label, string valueText, double ratio, Color fill)
    {
        HBoxContainer row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 10);
        Label l = MakeLabel(label, 13, TextLight);
        l.CustomMinimumSize = new Vector2(115, 0);
        row.AddChild(l);

        Control bar = MakeSleekBar(ratio, fill, 8f);
        bar.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        bar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(bar);

        Label v = MakeLabel(valueText, 12, TextSub);
        v.CustomMinimumSize = new Vector2(125, 0);
        v.HorizontalAlignment = HorizontalAlignment.Right;
        row.AddChild(v);
        return row;
    }

    private static PanelContainer MakeBadgePill(string text, Color accent, bool strong = false)
    {
        PanelContainer pill = new PanelContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        Color bg = strong ? Tint(accent, 0.22f, CardBgElevated) : Tint(accent, 0.12f, CardBg);
        Color border = new Color(accent.R, accent.G, accent.B, strong ? 0.85f : 0.48f);
        pill.AddThemeStyleboxOverride("panel", MakeFlatBox(bg, border, 1, 5, 8, 3));
        Label lbl = MakeLabel(text, 12, strong ? accent : new Color(MathF.Min(1f, accent.R + 0.15f), MathF.Min(1f, accent.G + 0.15f), MathF.Min(1f, accent.B + 0.15f)), bold: strong);
        lbl.HorizontalAlignment = HorizontalAlignment.Center;
        pill.AddChild(lbl);
        return pill;
    }

    private static PanelContainer MakeCard(
        Color? accentTop = null,
        Color? accentLeft = null,
        Color? border = null,
        Color? bg = null,
        int padH = 18,
        int padV = 15)
    {
        // Plan A: eliminate harsh 4-sided neon borders; use airy frosted-glass hairline cards.
        PanelContainer p = UiTheme.MakeGlassCard(
            elevated: bg.HasValue && bg.Value.R > CardBg.R + 0.01f,
            padH: padH,
            padV: padV,
            radius: 14,
            subtleBorder: border ?? (accentLeft.HasValue ? new Color(accentLeft.Value.R, accentLeft.Value.G, accentLeft.Value.B, 0.34f) : null));
        if (bg.HasValue && bg != CardBg && bg != CardBgElevated)
        {
            p.AddThemeStyleboxOverride("panel", UiTheme.MakeFlatBox(bg.Value, border ?? SubtleBorder, 1, 14, padH, padV, shadowSize: 12, shadowColor: new Color(0f, 0f, 0f, 0.28f)));
        }
        return p;
    }

    private static Panel MakeAccentStick(int w, int h, Color color, int radius = 2)
    {
        Panel p = new Panel { CustomMinimumSize = new Vector2(w, h) };
        StyleBoxFlat sb = new StyleBoxFlat { BgColor = color };
        sb.SetCornerRadiusAll(radius);
        p.AddThemeStyleboxOverride("panel", sb);
        return p;
    }

    private static Control MakeDivider()
    {
        return new ColorRect
        {
            Color = new Color(SubtleBorder.R, SubtleBorder.G, SubtleBorder.B, 0.45f),
            CustomMinimumSize = new Vector2(0, 1),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
    }

    private static StyleBoxFlat MakeFlatBox(Color bg, Color border, int borderW, int radius, int padH, int padV)
    {
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
        };
        box.SetBorderWidthAll(borderW);
        box.SetCornerRadiusAll(radius);
        return box;
    }

    private Control MakeSleekBar(double ratio, Color fill, float height = 10f)
    {
        Color startCol = UiTheme.Tint(fill, 0.52f, TrackBg);
        return UiCharts.MakeGradientBar(ratio, startCol, fill, height, anim: _chartAnim);
    }

    private static Label MakeLabel(string text, int size, Color color, bool bold = false, bool wrap = false)
    {
        Label l = new Label
        {
            Text = text,
            AutowrapMode = wrap ? TextServer.AutowrapMode.WordSmart : TextServer.AutowrapMode.Off,
        };
        l.AddThemeColorOverride("font_color", color);
        l.AddThemeFontSizeOverride("font_size", size);
        Font? f = bold ? (NameResolver.BoldFont ?? NameResolver.BodyFont) : NameResolver.BodyFont;
        if (f != null)
        {
            l.AddThemeFontOverride("font", f);
        }
        return l;
    }

    private static Button MakeFilterChip(string text, Color accent, bool selected, Action onClick)
    {
        Button b = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(0, 32),
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        ApplyFont(b, 13, bold: selected);
        Color normBg = selected ? Tint(accent, 0.20f, CardBgElevated) : CardBgElevated;
        Color hovBg = Tint(accent, 0.16f, CardBgElevated);
        b.AddThemeColorOverride("font_color", selected ? GoldBright : TextLight);
        b.AddThemeColorOverride("font_hover_color", GoldBright);
        b.AddThemeStyleboxOverride("normal", MakeFlatBox(normBg, selected ? accent : SubtleBorder, selected ? 2 : 1, 6, 12, 5));
        b.AddThemeStyleboxOverride("hover", MakeFlatBox(hovBg, accent, 1, 6, 12, 5));
        b.AddThemeStyleboxOverride("pressed", MakeFlatBox(hovBg, accent, 2, 6, 12, 5));
        b.AddThemeStyleboxOverride("focus", EmptyFocusBox);
        b.Pressed += onClick;
        return b;
    }

    private static Button MakeHeaderButton(string text, Action onClick, bool dangerHover = false)
    {
        Button b = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(0, 32),
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        ApplyFont(b, 13);
        Color hoverBorder = dangerHover ? LossRed : GoldBorder;
        Color hoverBg = dangerHover ? Tint(LossRed, 0.22f, CardBgElevated) : CardBgElevated;
        b.AddThemeColorOverride("font_color", TextLight);
        b.AddThemeColorOverride("font_hover_color", dangerHover ? LossRed : GoldBright);
        b.AddThemeStyleboxOverride("normal", MakeFlatBox(CardBg, SubtleBorder, 1, 6, 12, 6));
        b.AddThemeStyleboxOverride("hover", MakeFlatBox(hoverBg, hoverBorder, 1, 6, 12, 6));
        b.AddThemeStyleboxOverride("pressed", MakeFlatBox(hoverBg, hoverBorder, 1, 6, 12, 6));
        b.AddThemeStyleboxOverride("focus", EmptyFocusBox);
        b.Pressed += onClick;
        return b;
    }

    private static Button MakeTabButton(string text, Action onClick)
    {
        Button b = new Button
        {
            Text = text,
            CustomMinimumSize = new Vector2(0, 42),
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        ApplyFont(b, 14, bold: true);
        b.AddThemeStyleboxOverride("focus", EmptyFocusBox);
        b.Pressed += onClick;
        return b;
    }

    private static void ApplyFont(Control c, int size, bool bold = false)
    {
        c.AddThemeFontSizeOverride("font_size", size);
        Font? f = bold ? (NameResolver.BoldFont ?? NameResolver.BodyFont) : NameResolver.BodyFont;
        if (f != null)
        {
            c.AddThemeFontOverride("font", f);
        }
    }

    private static void SetChildrenIgnoreMouse(Node root)
    {
        foreach (Node ch in root.GetChildren())
        {
            if (ch is Control ctrl)
            {
                ctrl.MouseFilter = Control.MouseFilterEnum.Ignore;
            }
        }
    }

    private static Color Tint(Color accent, float alpha, Color baseBg)
    {
        return new Color(
            baseBg.R * (1f - alpha) + accent.R * alpha,
            baseBg.G * (1f - alpha) + accent.G * alpha,
            baseBg.B * (1f - alpha) + accent.B * alpha,
            baseBg.A);
    }

    private static Color OutcomeColor(string outcome) => outcome switch
    {
        "VICTORY" => WinGreen,
        "IN_PROGRESS" => AccentBlue,
        "ABANDONED" => AccentAmber,
        _ => LossRed,
    };

    private static string T(string zh, string en) => Labels.Chinese ? zh : en;

    private static string DisplayPlayerName(PlayerRunStats p)
    {
        return DisplayPlayerNameText(p.PlayerName, p.IsMe, p.Character);
    }

    private static string DisplayPlayerNameText(string rawName, bool isMe = false, string charId = "")
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return isMe ? T("我", "Me") : (string.IsNullOrEmpty(charId) ? T("队友", "Teammate") : NameResolver.CharName(charId));
        }
        if (!Labels.Chinese)
        {
            if (rawName == "我") return "Me";
            if (rawName.StartsWith("队友 ", StringComparison.Ordinal))
            {
                return "Teammate " + rawName.Substring(3);
            }
        }
        return rawName;
    }

    private static string AwardValueText(AwardRecord a)
    {
        if (!Labels.Chinese && !string.IsNullOrWhiteSpace(a.ValueTextEn))
        {
            return a.ValueTextEn;
        }
        return a.ValueText;
    }

    private static string OutcomeLabel(string outcome) => outcome switch
    {
        "VICTORY" => T("胜利", "VICTORY"),
        "DEFEAT" => T("阵亡", "DEFEAT"),
        "ABANDONED" => T("放弃", "ABANDONED"),
        "IN_PROGRESS" => T("进行中", "LIVE"),
        _ => T("已保存/退出", "SAVED"),
    };

    private static Color RoomAccent(string roomType) => (roomType ?? "").Trim().ToLowerInvariant() switch
    {
        "boss" => LossRed,
        "elite" => AccentAmber,
        "shop" => GoldBright,
        "restsite" or "rest_site" => WinGreen,
        "treasure" => GoldPrimary,
        "unknown" or "event" => AccentPurple,
        _ => AccentBlue,
    };

    private static Color CharacterAccent(string charId)
    {
        string c = AnalyticsAggregator.NormalizeCharacterId(charId);
        return c switch
        {
            "IRONCLAD" => new Color(0.88f, 0.35f, 0.33f),
            "SILENT" => new Color(0.32f, 0.78f, 0.50f),
            "DEFECT" => new Color(0.33f, 0.68f, 0.92f),
            "REGENT" => GoldPrimary,
            "NECROBINDER" => new Color(0.68f, 0.46f, 0.90f),
            "FOOL" => new Color(0.28f, 0.78f, 0.76f),
            "WATCHER" => new Color(0.76f, 0.44f, 0.84f),
            _ => new Color(0.84f, 0.62f, 0.38f),
        };
    }

    private static Color AwardAccent(string awardId) => awardId switch
    {
        "the_carry" or "burst_king" => GoldBright,
        "the_wall" or "protector" or "unscathed" => AccentBlue,
        "medic" => WinGreen,
        "executioner" or "punching_bag" => LossRed,
        "debuff_master" => AccentPurple,
        "siege_breaker" => AccentAmber,
        _ => GoldPrimary,
    };

    private static string ShortDate(string iso)
    {
        if (DateTimeOffset.TryParse(iso, out var dto))
        {
            return dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        }
        return iso.Length > 16 ? iso.Substring(0, 16) : iso;
    }

    private static string ShortDateShort(string iso)
    {
        if (DateTimeOffset.TryParse(iso, out var dto))
        {
            return dto.ToLocalTime().ToString("MM-dd");
        }
        return "";
    }

    private static string FormatPct(double num, double den)
    {
        return den > 0 ? $"{(100.0 * num / den):0.0}%" : "-";
    }

    private static void ClearChildren(Node parent)
    {
        foreach (Node ch in parent.GetChildren())
        {
            parent.RemoveChild(ch);
            ch.QueueFree();
        }
    }

    public void Dispose()
    {
        _chartAnim.Reset();
        try
        {
            if (_layer != null && GodotObject.IsInstanceValid(_layer))
            {
                _layer.QueueFree();
            }
        }
        catch { }
    }
}
