using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Platform;
using SpireAdvisor;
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
    private Label? _statusLabel;
    private Button? _vanillaBtn;
    private Button? _modeBtn;
    private Button? _outcomeBtn;
    private Button? _telemetryBtn;
    private Control? _consentOverlay;
    private readonly Button[] _tabButtons = new Button[5];
    private VBoxContainer? _contentBox;

    private TabKind _activeTab = TabKind.Overview;
    private readonly AnalyticsFilter _filter = new();
    private int _cardScopeMode; // 0: 两类分看, 1: 仅本职业, 2: 仅其他牌
    private List<WhoCarriedSummary>? _cachedRuns;
    private WhoCarriedSummary? _liveSummary;
    private WhoCarriedSummary? _selectedRun;
    private bool _isLoading;
    private bool _dirty = true;

    // Obsidian & Burnished Gold Dark-Fantasy Palette
    private static readonly Color BgDim = new(0.020f, 0.020f, 0.030f, 0.82f);
    private static readonly Color ModalBg = new(0.067f, 0.075f, 0.102f, 0.985f);
    private static readonly Color HeaderBg = new(0.090f, 0.098f, 0.133f, 1.0f);
    private static readonly Color TabStripBg = new(0.055f, 0.062f, 0.086f, 1.0f);
    private static readonly Color CardBg = new(0.102f, 0.114f, 0.153f, 0.98f);
    private static readonly Color CardBgElevated = new(0.125f, 0.141f, 0.188f, 0.98f);
    private static readonly Color RowAltBg = new(0.082f, 0.090f, 0.122f, 0.88f);
    private static readonly Color TrackBg = new(0.047f, 0.055f, 0.078f, 1.0f);

    private static readonly Color GoldPrimary = new(0.89f, 0.72f, 0.36f);
    private static readonly Color GoldBright = new(0.96f, 0.84f, 0.52f);
    private static readonly Color GoldBorder = new(0.76f, 0.60f, 0.28f, 0.85f);
    private static readonly Color SubtleBorder = new(0.22f, 0.25f, 0.33f, 0.78f);

    private static readonly Color TextLight = new(0.95f, 0.93f, 0.88f);
    private static readonly Color TextSub = new(0.64f, 0.67f, 0.75f);
    private static readonly Color TextMuted = new(0.45f, 0.48f, 0.56f);

    private static readonly Color WinGreen = new(0.29f, 0.78f, 0.53f);
    private static readonly Color LossRed = new(0.88f, 0.36f, 0.36f);
    private static readonly Color AccentBlue = new(0.35f, 0.69f, 0.88f);
    private static readonly Color AccentPurple = new(0.67f, 0.49f, 0.88f);
    private static readonly Color AccentAmber = new(0.91f, 0.62f, 0.28f);

    private static readonly StyleBoxEmpty EmptyFocusBox = new();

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
            Render();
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
    }

    public void Close()
    {
        if (_consentOverlay != null && GodotObject.IsInstanceValid(_consentOverlay))
        {
            _consentOverlay.Visible = false;
        }
        if (_rootControl != null && GodotObject.IsInstanceValid(_rootControl))
        {
            _rootControl.Visible = false;
        }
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
            _statusLabel.Text = "正在加载全量对局历史...";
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
        dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        dim.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
            {
                Close();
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
        };
        StyleBoxFlat modalBox = new StyleBoxFlat
        {
            BgColor = ModalBg,
            BorderColor = GoldBorder,
            ShadowSize = 24,
            ShadowColor = new Color(0f, 0f, 0f, 0.65f),
            ShadowOffset = new Vector2(0f, 8f),
        };
        modalBox.SetBorderWidthAll(2);
        modalBox.SetCornerRadiusAll(12);
        modalBox.SetContentMarginAll(0);
        _modalPanel.AddThemeStyleboxOverride("panel", modalBox);
        center.AddChild(_modalPanel);

        VBoxContainer mainVBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        mainVBox.AddThemeConstantOverride("separation", 0);
        _modalPanel.AddChild(mainVBox);

        // 1. Edge-to-Edge Header Surface
        PanelContainer headerSurface = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        StyleBoxFlat headerBox = new StyleBoxFlat
        {
            BgColor = HeaderBg,
            BorderColor = SubtleBorder,
            CornerRadiusTopLeft = 10,
            CornerRadiusTopRight = 10,
            BorderWidthBottom = 1,
            ContentMarginLeft = 22,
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
        Panel accentBar = MakeAccentStick(4, 24, GoldBright);
        accentBar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        brandGroup.AddChild(accentBar);
        brandGroup.AddChild(MakeLabel("杀戮尖塔 II", 20, GoldBright, bold: true));
        Label subTitle = MakeLabel("· 战绩与风格分析中心", 15, TextSub);
        subTitle.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        brandGroup.AddChild(subTitle);
        header.AddChild(brandGroup);

        _vanillaBtn = MakeHeaderButton("", () =>
        {
            _filter.VanillaOnly = !_filter.VanillaOnly;
            Render();
        });
        header.AddChild(_vanillaBtn);

        _modeBtn = MakeHeaderButton("", () =>
        {
            _filter.Mode = (RunModeFilter)(((int)_filter.Mode + 1) % 3);
            Render();
        });
        header.AddChild(_modeBtn);

        _outcomeBtn = MakeHeaderButton("", () =>
        {
            _filter.Outcome = (OutcomeFilter)(((int)_filter.Outcome + 1) % 3);
            Render();
        });
        header.AddChild(_outcomeBtn);

        _telemetryBtn = MakeHeaderButton("", ToggleTelemetryOptIn);
        _telemetryBtn.TooltipText = "开启后在原版完赛局结束时，后台匿名上传对局与抓牌统计（不含昵称与 Steam ID）";
        header.AddChild(_telemetryBtn);

        header.AddChild(MakeHeaderButton("↻ 刷新", () =>
        {
            _dirty = true;
            TriggerAsyncReload();
        }));

        Button closeBtn = MakeHeaderButton("×", Close, dangerHover: true);
        closeBtn.CustomMinimumSize = new Vector2(36, 32);
        ApplyFont(closeBtn, 16, bold: true);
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

        string[] tabNames =
        {
            "◆ 本局战绩",
            "◆ 总览与胜率",
            "◆ 卡牌抓取率",
            "◆ 打法与运营",
            "◆ 历史对局",
        };
        for (int i = 0; i < 5; i++)
        {
            TabKind tk = (TabKind)i;
            Button btn = MakeTabButton(tabNames[i], () =>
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

        BuildConsentDialog(full);

        _rootControl = full;
        _layer.AddChild(full);
        root.AddChild(_layer);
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

        v.AddChild(MakeSectionHeader("匿名社区数据贡献说明", "完全自愿 · 可随时关闭", GoldBright));
        v.AddChild(MakeDivider());
        v.AddChild(MakeLabel("是否愿意开启匿名对局统计贡献，用于汇聚全服胜率、卡牌抓取率及 AI 选牌研究？", 14, TextLight, bold: true, wrap: true));
        v.AddChild(MakeLabel("• 默认关闭：完全尊重隐私，顶部「数据贡献」按钮随时可一键开关。", 13, TextSub, wrap: true));
        v.AddChild(MakeLabel("• 仅传原版：仅在单人/联机原版完赛局结束时，后台压缩异步发送统计摘要（约 5–15 KB，不卡顿游戏）。", 13, TextSub, wrap: true));
        v.AddChild(MakeLabel("• 绝对匿名：绝不上传玩家昵称、Steam ID、好友列表、聊天或本地文件路径。", 13, WinGreen, wrap: true));

        HBoxContainer btnRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        btnRow.AddThemeConstantOverride("separation", 12);
        btnRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });

        Button declineBtn = MakeHeaderButton("暂不开启", () =>
        {
            _cfg.TelemetryEnabled = false;
            _cfg.TelemetryPrompted = true;
            SaveConfigSafe();
            shade.Visible = false;
            SyncHeaderControls();
        });
        declineBtn.CustomMinimumSize = new Vector2(110, 36);
        btnRow.AddChild(declineBtn);

        Button acceptBtn = MakeFilterChip("同意开启匿名贡献", WinGreen, selected: true, () =>
        {
            _cfg.TelemetryEnabled = true;
            _cfg.TelemetryPrompted = true;
            SaveConfigSafe();
            shade.Visible = false;
            SyncHeaderControls();
        });
        acceptBtn.CustomMinimumSize = new Vector2(168, 36);
        btnRow.AddChild(acceptBtn);

        v.AddChild(btnRow);
        full.AddChild(shade);
        _consentOverlay = shade;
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

    private void Render()
    {
        if (_contentBox == null || !GodotObject.IsInstanceValid(_contentBox))
        {
            return;
        }
        ClearChildren(_contentBox);
        SyncHeaderControls();

        List<WhoCarriedSummary> allRuns = _cachedRuns ?? new List<WhoCarriedSummary>();
        AggregatedReport report = AnalyticsAggregator.BuildReport(allRuns, _filter);

        if (_statusLabel != null && GodotObject.IsInstanceValid(_statusLabel))
        {
            _statusLabel.Text = _isLoading
                ? "正在扫描历史记录..."
                : $"共 {report.TotalLoadedRuns} 局 · 筛选 {report.FilteredRunsCount} 局";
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
    }

    private void SyncHeaderControls()
    {
        if (_vanillaBtn != null)
        {
            _vanillaBtn.Text = _filter.VanillaOnly ? "仅看原版 ✓" : "包含模组局";
            Color accent = _filter.VanillaOnly ? WinGreen : SubtleBorder;
            Color bg = _filter.VanillaOnly ? Tint(WinGreen, 0.16f, CardBg) : CardBg;
            _vanillaBtn.AddThemeStyleboxOverride("normal", MakeFlatBox(bg, accent, 1, 6, 12, 6));
            _vanillaBtn.AddThemeColorOverride("font_color", _filter.VanillaOnly ? WinGreen : TextLight);
        }
        if (_modeBtn != null)
        {
            _modeBtn.Text = _filter.Mode switch
            {
                RunModeFilter.Solo => "模式: 仅单人",
                RunModeFilter.Coop => "模式: 仅联机",
                _ => "模式: 全部",
            };
        }
        if (_outcomeBtn != null)
        {
            _outcomeBtn.Text = _filter.Outcome switch
            {
                OutcomeFilter.Victory => "结局: 仅胜利",
                OutcomeFilter.Defeat => "结局: 仅失败",
                _ => "结局: 全部",
            };
        }
        if (_telemetryBtn != null)
        {
            bool on = _cfg.TelemetryEnabled;
            _telemetryBtn.Text = on ? "数据贡献: 开 ✓" : "数据贡献: 关";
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
            backBar.AddChild(MakeHeaderButton("‹ 返回当前/最新对局", () =>
            {
                _selectedRun = null;
                Render();
            }));
            backBar.AddChild(MakeBadgePill($"正在查看历史对局 · {ShortDate(target?.StartedAt ?? "")}", AccentBlue));
            _contentBox!.AddChild(backBar);
        }

        if (target == null)
        {
            PanelContainer emptyCard = MakeCard(accentLeft: GoldPrimary);
            VBoxContainer ev = new VBoxContainer();
            ev.AddThemeConstantOverride("separation", 6);
            emptyCard.AddChild(ev);
            ev.AddChild(MakeLabel("暂无对局数据", 16, GoldBright, bold: true));
            ev.AddChild(MakeLabel("开始单人或多人联机游玩一局后，这里会实时显示完整战斗与队友贡献分析。", 14, TextSub, wrap: true));
            _contentBox!.AddChild(emptyCard);
            return;
        }

        // Hero Banner Card
        string outText = OutcomeLabel(target.Outcome);
        Color outColor = OutcomeColor(target.Outcome);
        PlayerRunStats? primaryPlayer = target.GetLocalPlayer() ?? target.Players.FirstOrDefault();
        string heroTitle = target.IsMultiplayer
            ? $"多人联机 ({target.Players.Count}人) · 进阶 {target.Ascension}"
            : $"{(primaryPlayer != null ? NameResolver.CharName(primaryPlayer.Character) : "未知角色")} · 进阶 {target.Ascension}";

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
        PanelContainer floorPill = MakeBadgePill($"第{target.Act}幕 第{target.Floor}层", GoldPrimary);
        floorPill.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        titleRow.AddChild(floorPill);
        heroLeft.AddChild(titleRow);

        HBoxContainer metaRow = new HBoxContainer();
        metaRow.AddThemeConstantOverride("separation", 8);
        metaRow.AddChild(MakeBadgePill(target.IsMultiplayer ? "多人联机" : "单人模式", AccentBlue));
        metaRow.AddChild(MakeBadgePill(target.HasModdedContent ? "含模组" : "原版", target.HasModdedContent ? AccentAmber : WinGreen));
        metaRow.AddChild(MakeBadgePill(target.SourceTag == "recorded" ? "本模组实时记录" : "游戏历史存档", TextSub));
        string killedBy = NameResolver.EncounterOrMonsterName(target.KilledBy);
        if (!string.IsNullOrEmpty(killedBy))
        {
            metaRow.AddChild(MakeBadgePill($"死于: {killedBy}", LossRed, strong: true));
        }
        heroLeft.AddChild(metaRow);

        VBoxContainer heroRight = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        heroRight.AddThemeConstantOverride("separation", 4);
        Label dmgHdr = MakeLabel(target.HasCombatStats ? "团队总伤害" : "对局时间", 12, TextSub);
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
            Label timeLbl = MakeLabel($"开始于 {ShortDate(target.StartedAt)}", 11, TextMuted);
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
                pHead.AddChild(MakeBadgePill("全场凯瑞", GoldBright, strong: true));
            }
            else if (target.IsMultiplayer)
            {
                pHead.AddChild(MakeBadgePill($"#{idx + 1}", TextSub));
            }
            string meTag = p.IsMe && target.IsMultiplayer ? " (我)" : "";
            pHead.AddChild(MakeLabel($"{p.PlayerName}{meTag}", 17, isCarry ? GoldBright : TextLight, bold: true));
            pHead.AddChild(MakeBadgePill(NameResolver.CharName(p.Character), charAccent));
            if (p.Deaths > 0)
            {
                pHead.AddChild(MakeBadgePill($"倒地 ×{p.Deaths}", LossRed));
            }
            Control pSpacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            pHead.AddChild(pSpacer);
            pHead.AddChild(MakeLabel($"生命 {p.FinalHp}/{p.FinalMaxHp} · {p.Deck.Count}牌 · {p.Relics.Count}遗物", 12, TextSub));
            pv.AddChild(pHead);

            if (target.HasCombatStats)
            {
                // Damage Share Bar
                VBoxContainer dmgWrap = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                dmgWrap.AddThemeConstantOverride("separation", 5);
                HBoxContainer dmgLabels = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                dmgLabels.AddChild(MakeLabel("总伤害贡献", 12, TextSub));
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
                tileGrid.AddChild(MakeStatTile("总格挡", $"{p.BlockGenerated:N0}", AccentBlue));
                tileGrid.AddChild(MakeStatTile("承伤", $"{p.DamageTaken:N0}", p.DamageTaken > 0 ? LossRed : TextLight));
                tileGrid.AddChild(MakeStatTile("治疗", $"{p.HpHealed:N0}", WinGreen));
                tileGrid.AddChild(MakeStatTile("击杀 / 破盾", $"{p.Kills} / {p.BlockBrokenDamage:N0}", TextLight));
                tileGrid.AddChild(MakeStatTile("单回合峰值", $"{p.MaxTurnDamage:N0}", GoldPrimary));
                tileGrid.AddChild(MakeStatTile("出牌总数", $"{p.CardsPlayed:N0}", TextLight, $"攻{p.AttacksPlayed} 技{p.SkillsPlayed} 能{p.PowersPlayed}"));
                tileGrid.AddChild(MakeStatTile("施加负面", $"{p.DebuffsApplied:N0} 层", AccentPurple));
                tileGrid.AddChild(MakeStatTile("金币收支", $"+{p.GoldGained} / -{p.GoldSpent}", AccentAmber, $"耗能 {p.EnergySpent} · 药水 {p.PotionsUsed}"));
                pv.AddChild(tileGrid);

                if (target.IsMultiplayer && (p.BlockGivenToTeammates > 0 || p.BuffsGivenToTeammates > 0))
                {
                    HBoxContainer coopRow = new HBoxContainer();
                    coopRow.AddThemeConstantOverride("separation", 8);
                    coopRow.AddChild(MakeBadgePill($"支援队友: 格挡 +{p.BlockGivenToTeammates} · 增益 +{p.BuffsGivenToTeammates}", WinGreen, strong: true));
                    pv.AddChild(coopRow);
                }
            }
            else
            {
                GridContainer basicGrid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                basicGrid.AddThemeConstantOverride("h_separation", 8);
                basicGrid.AddChild(MakeStatTile("承伤", $"{p.DamageTaken:N0}", LossRed));
                basicGrid.AddChild(MakeStatTile("治疗", $"{p.HpHealed:N0}", WinGreen));
                basicGrid.AddChild(MakeStatTile("金币收支", $"+{p.GoldGained} / -{p.GoldSpent}", AccentAmber));
                pv.AddChild(basicGrid);
                pv.AddChild(MakeLabel("注：游戏原生历史存档仅含宏观统计，不含逐卡战斗伤害明细。", 12, TextMuted, wrap: true));
            }

            // Top-5 Damage Sources
            if (p.DamageBySource.Count > 0)
            {
                pv.AddChild(MakeDivider());
                pv.AddChild(MakeSectionHeader("伤害来源前5", $"占总伤害比例", AccentBlue));
                foreach (var kv in p.DamageBySource.OrderByDescending(x => x.Value).Take(5))
                {
                    double spct = p.TotalDamage > 0 ? (double)kv.Value / p.TotalDamage : 0.0;
                    HBoxContainer srcRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                    srcRow.AddThemeConstantOverride("separation", 10);
                    Label sName = MakeLabel(NameResolver.CardName(kv.Key), 13, TextLight);
                    sName.CustomMinimumSize = new Vector2(150, 0);
                    srcRow.AddChild(sName);

                    Control sBar = MakeSleekBar(spct, topAccent, 7f);
                    sBar.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                    sBar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
                    srcRow.AddChild(sBar);

                    Label sVal = MakeLabel($"{kv.Value:N0} ({100.0 * spct:0.0}%)", 12, TextSub);
                    sVal.CustomMinimumSize = new Vector2(110, 0);
                    sVal.HorizontalAlignment = HorizontalAlignment.Right;
                    srcRow.AddChild(sVal);
                    pv.AddChild(srcRow);
                }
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
            awBox.AddChild(MakeSectionHeader("本局称号榜", $"共 {target.Awards.Count} 项", GoldPrimary));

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
                bv.AddChild(MakeLabel(aw.TitleZh, 14, awColor, bold: true));
                bv.AddChild(MakeLabel(aw.ValueText, 15, TextLight, bold: true));
                bv.AddChild(MakeLabel($"{aw.WinnerName} · {NameResolver.CharName(aw.WinnerCharacter)}", 12, TextSub));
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
            fBox.AddChild(MakeSectionHeader("战斗伤害时间线", $"最近 {Math.Min(18, target.Fights.Count)} 场", AccentBlue));

            int fIdx = 0;
            foreach (FightRecord fr in target.Fights.TakeLast(18))
            {
                PanelContainer rowPanel = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                rowPanel.AddThemeStyleboxOverride("panel", MakeFlatBox(fIdx % 2 == 0 ? RowAltBg : CardBgElevated, Colors.Transparent, 0, 6, 10, 6));
                fIdx++;

                HBoxContainer row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                row.AddThemeConstantOverride("separation", 10);
                rowPanel.AddChild(row);

                Label fl = MakeLabel($"第{fr.Floor}层", 12, GoldPrimary, bold: true);
                fl.CustomMinimumSize = new Vector2(54, 0);
                row.AddChild(fl);

                Color roomCol = RoomAccent(fr.RoomType);
                row.AddChild(MakeBadgePill(NameResolver.RoomName(fr.RoomType), roomCol));

                string encName = NameResolver.EncounterOrMonsterName(fr.Encounter);
                Label encLbl = MakeLabel(string.IsNullOrEmpty(encName) ? "未知遭遇" : encName, 13, TextLight);
                encLbl.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                row.AddChild(encLbl);

                row.AddChild(MakeLabel($"{fr.Turns} 回合", 12, TextMuted));

                string parts = string.Join("  |  ", ranked.Select(p =>
                {
                    fr.DamageByPlayer.TryGetValue(p.Seat, out int d);
                    fr.DamageTakenByPlayer.TryGetValue(p.Seat, out int dt);
                    return ranked.Count > 1 ? $"{p.PlayerName} 伤{d}/承{dt}" : $"输出 {d:N0} · 承伤 {dt:N0}";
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
        dBox.AddChild(MakeSectionHeader("最终卡组与单卡伤害", "按累计伤害排序", GoldPrimary));

        foreach (PlayerRunStats p in ranked)
        {
            HBoxContainer ph = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            ph.AddThemeConstantOverride("separation", 8);
            ph.AddChild(MakeLabel(p.PlayerName, 14, TextLight, bold: true));
            ph.AddChild(MakeBadgePill(NameResolver.CharName(p.Character), CharacterAccent(p.Character)));
            ph.AddChild(MakeLabel($"共 {p.Deck.Count} 张", 12, TextSub));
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
    // Tab 2: 总览与胜率 (Overview)
    // ------------------------------------------------------------------

    private void RenderOverviewTab(AggregatedReport r)
    {
        if (r.FilteredRunsCount == 0)
        {
            PanelContainer empty = MakeCard(accentLeft: AccentAmber);
            empty.AddChild(MakeLabel("当前筛选条件下暂无对局数据，可尝试切换顶部「仅看原版 / 包含模组局」或模式筛选。", 15, TextSub, wrap: true));
            _contentBox!.AddChild(empty);
            return;
        }

        // Top 4 KPI Hero Cards
        HBoxContainer kpiRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        kpiRow.AddThemeConstantOverride("separation", 12);
        _contentBox!.AddChild(kpiRow);

        kpiRow.AddChild(MakeKpiCard("总胜率", FormatPct(r.Wins, r.FinishedRuns), $"{r.Wins} 胜 / {r.FinishedRuns} 完赛局", GoldBright));
        kpiRow.AddChild(MakeKpiCard("单人胜率", FormatPct(r.SoloWins, r.SoloFinished), $"{r.SoloWins} 胜 / {r.SoloFinished} 完赛局", WinGreen));
        kpiRow.AddChild(MakeKpiCard("联机胜率", FormatPct(r.CoopWins, r.CoopFinished), $"{r.CoopWins} 胜 / {r.CoopFinished} 完赛局", AccentBlue));
        kpiRow.AddChild(MakeKpiCard("平均层数 / 牌组", $"{r.AvgFloor:0.0} 层", $"平均卡组 {r.AvgDeckSize:0.0} 张", AccentPurple));

        // Character Winrates Table
        PanelContainer charCard = MakeCard();
        VBoxContainer charBox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        charBox.AddThemeConstantOverride("separation", 8);
        charCard.AddChild(charBox);
        charBox.AddChild(MakeSectionHeader("分角色胜率统计", $"共 {r.CharacterStats.Count} 位角色", GoldPrimary));

        HBoxContainer chHead = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        chHead.AddThemeConstantOverride("separation", 12);
        Label hChar = MakeLabel("角色", 12, TextMuted); hChar.CustomMinimumSize = new Vector2(180, 0); chHead.AddChild(hChar);
        Label hRec = MakeLabel("战绩明细", 12, TextMuted); hRec.CustomMinimumSize = new Vector2(360, 0); chHead.AddChild(hRec);
        Label hRate = MakeLabel("胜率", 12, TextMuted); hRate.CustomMinimumSize = new Vector2(72, 0); hRate.HorizontalAlignment = HorizontalAlignment.Right; chHead.AddChild(hRate);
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
            Panel dot = MakeAccentStick(8, 8, chAccent, radius: 4);
            dot.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            nameWrap.AddChild(dot);
            nameWrap.AddChild(MakeLabel(NameResolver.CharName(cr.Character), 14, TextLight, bold: true));
            row.AddChild(nameWrap);

            Label cntLbl = MakeLabel($"总 {cr.Total} 局 · 完赛 {cr.Finished} · 胜 {cr.Wins} · 均层 {cr.AvgFloor:0.0}", 13, TextSub);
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
        ascBox.AddChild(MakeSectionHeader("分进阶胜率", "从高到低 / 进阶分布", AccentBlue));
        foreach (AscensionStatRow ar in r.AscensionStats)
        {
            double wr = ar.Finished > 0 ? (double)ar.Wins / ar.Finished : 0.0;
            HBoxContainer aRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            aRow.AddThemeConstantOverride("separation", 10);
            Label aLbl = MakeLabel($"进阶 {ar.Ascension}", 13, TextLight, bold: true);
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
        mateBox.AddChild(MakeSectionHeader("联机队友战绩榜", "按同队场次排序", GoldPrimary));
        if (r.TeammateStats.Count == 0)
        {
            mateBox.AddChild(MakeLabel("暂无联机队友记录", 13, TextMuted));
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
                Label mName = MakeLabel(tm.PlayerName, 13, TextLight, bold: true);
                mName.CustomMinimumSize = new Vector2(120, 0);
                mRow.AddChild(mName);

                Control mBar = MakeSleekBar(wr, WinGreen, 8f);
                mBar.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                mBar.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
                mRow.AddChild(mBar);

                Label mStat = MakeLabel($"{tm.Runs} 局 · {FormatPct(tm.Wins, tm.Finished)}", 12, TextSub);
                mStat.CustomMinimumSize = new Vector2(100, 0);
                mStat.HorizontalAlignment = HorizontalAlignment.Right;
                mRow.AddChild(mStat);

                if (tm.Carries > 0)
                {
                    mRow.AddChild(MakeBadgePill($"凯瑞 {tm.Carries}", GoldPrimary));
                }
                mateBox.AddChild(mRow);
            }
        }
        split.AddChild(mateCard);
    }

    // ------------------------------------------------------------------
    // Tab 3: 卡牌抓取率 (Card Pick Rates)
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
        topBar.AddChild(MakeLabel("角色筛选", 14, TextLight, bold: true));

        Control spacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        topBar.AddChild(spacer);

        Button scopeBtn = MakeHeaderButton(
            "分类: " + (_cardScopeMode switch
            {
                1 => "仅看本职业",
                2 => "仅看其他牌",
                _ => "两类分看",
            }),
            () =>
            {
                _cardScopeMode = (_cardScopeMode + 1) % 3;
                Render();
            });
        topBar.AddChild(scopeBtn);

        Button sortBtn = MakeHeaderButton(
            "排序: " + (_filter.CardSort switch
            {
                CardSortMode.PickRateDesc => "抓取率 ↓",
                CardSortMode.PickRateAsc => "抓取率 ↑",
                _ => "出现次数 ↓",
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

        charFlow.AddChild(MakeFilterChip("全部角色", GoldPrimary, _filter.Character == "ALL", () =>
        {
            _filter.Character = "ALL";
            Render();
        }));
        foreach (string ch in r.AvailableCharacters.Take(30))
        {
            string cap = ch;
            bool sel = string.Equals(_filter.Character, cap, StringComparison.OrdinalIgnoreCase);
            charFlow.AddChild(MakeFilterChip(NameResolver.CharName(cap), CharacterAccent(cap), sel, () =>
            {
                _filter.Character = cap;
                Render();
            }));
        }
        filterWrap.AddChild(charFlow);
        _contentBox!.AddChild(filterCard);

        bool allChars = _filter.Character == "ALL";
        List<CardStatRow> primaryCards;
        List<CardStatRow> otherCards;
        if (allChars)
        {
            primaryCards = r.CardStats.Where(c => NameResolver.IsAnyCharacterCard(c.CardId)).ToList();
            otherCards = r.CardStats.Where(c => !NameResolver.IsAnyCharacterCard(c.CardId)).ToList();
        }
        else
        {
            primaryCards = r.CardStats.Where(c => NameResolver.IsCardOwnedByCharacter(c.CardId, _filter.Character)).ToList();
            otherCards = r.CardStats.Where(c => !NameResolver.IsCardOwnedByCharacter(c.CardId, _filter.Character)).ToList();
        }

        // Pick-Rate Summary & Top Upgrade / Remove Chips
        PanelContainer summaryCard = MakeCard();
        VBoxContainer sv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        sv.AddThemeConstantOverride("separation", 10);
        summaryCard.AddChild(sv);

        GridContainer cTiles = new GridContainer { Columns = 4, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        cTiles.AddThemeConstantOverride("h_separation", 10);
        cTiles.AddChild(MakeStatTile("选牌决策总次数", $"{r.CardChoiceEvents:N0}", GoldBright));
        cTiles.AddChild(MakeStatTile("跳过选牌次数", $"{r.CardSkippedEvents:N0}", AccentBlue));
        cTiles.AddChild(MakeStatTile("总跳牌率", FormatPct(r.CardSkippedEvents, r.CardChoiceEvents), WinGreen));
        cTiles.AddChild(MakeStatTile(
            allChars ? "职业 / 非职业牌" : "本职业 / 其他牌",
            $"{primaryCards.Count} / {otherCards.Count}",
            GoldPrimary,
            $"共 {r.CardStats.Count} 张"));
        sv.AddChild(cTiles);

        if (r.TopUpgradedCards.Count > 0)
        {
            HBoxContainer upRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            upRow.AddThemeConstantOverride("separation", 10);
            Label upLbl = MakeLabel("最常升级前8", 13, AccentAmber, bold: true);
            upLbl.CustomMinimumSize = new Vector2(96, 0);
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
            Label rmLbl = MakeLabel("最常移除前8", 13, LossRed, bold: true);
            rmLbl.CustomMinimumSize = new Vector2(96, 0);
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
            ? "各职业专属卡牌"
            : $"{NameResolver.CharName(_filter.Character)} · 本职业卡牌";
        Color primaryAccent = allChars ? AccentBlue : CharacterAccent(_filter.Character);
        string otherTitle = allChars
            ? "无色 / 事件 / 其他卡牌"
            : "其他卡牌（无色 / 跨职业 / 特殊）";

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
            ? $"共 {cards.Count} 张牌 · 显示前 {maxRows} 项"
            : $"共 {cards.Count} 张牌";
        tv.AddChild(MakeSectionHeader(title, sub, accent));

        if (cards.Count == 0)
        {
            tv.AddChild(MakeLabel("暂无此类选牌记录", 13, TextMuted));
        }
        else
        {
            HBoxContainer tHead = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            tHead.AddThemeConstantOverride("separation", 10);
            Label h1 = MakeLabel("卡牌名称", 12, TextMuted);
            h1.CustomMinimumSize = new Vector2(showOriginBadge ? 190 : 240, 0);
            tHead.AddChild(h1);
            if (showOriginBadge)
            {
                Label ho = MakeLabel("来源", 12, TextMuted);
                ho.CustomMinimumSize = new Vector2(96, 0);
                tHead.AddChild(ho);
            }
            Label h2 = MakeLabel("抓取 / 出现", 12, TextMuted);
            h2.CustomMinimumSize = new Vector2(105, 0);
            tHead.AddChild(h2);
            Label h3 = MakeLabel("抓取率", 12, TextMuted);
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
                Color barColor = c.PickRate >= 0.65 ? WinGreen : (c.PickRate >= 0.35 ? AccentBlue : AccentAmber);
                PanelContainer rowPanel = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                rowPanel.AddThemeStyleboxOverride("panel", MakeFlatBox(cIdx % 2 == 0 ? RowAltBg : CardBg, Colors.Transparent, 0, 5, 10, 6));
                cIdx++;

                HBoxContainer row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                row.AddThemeConstantOverride("separation", 10);
                rowPanel.AddChild(row);

                Label nLbl = MakeLabel(NameResolver.CardName(c.CardId), 13, TextLight, bold: c.PickRate >= 0.65);
                nLbl.CustomMinimumSize = new Vector2(showOriginBadge ? 190 : 240, 0);
                row.AddChild(nLbl);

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
                    HBoxContainer origWrap = new HBoxContainer { CustomMinimumSize = new Vector2(96, 0) };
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
    // Tab 4: 打法与运营 (Playstyle)
    // ------------------------------------------------------------------

    private void RenderPlaystyleTab(AggregatedReport r)
    {
        GridContainer grid2x2 = new GridContainer { Columns = 2, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        grid2x2.AddThemeConstantOverride("h_separation", 12);
        grid2x2.AddThemeConstantOverride("v_separation", 12);
        _contentBox!.AddChild(grid2x2);

        // 1. Campfire Habits
        PanelContainer restCard = MakeCard(accentTop: AccentAmber);
        VBoxContainer rv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rv.AddThemeConstantOverride("separation", 10);
        restCard.AddChild(rv);
        rv.AddChild(MakeSectionHeader("火堆选择习惯", $"休息平均血线 {r.AvgHealHpPct:0.0}%", AccentAmber));
        int totalRest = r.RestSmithCount + r.RestHealCount + r.RestOtherCount;
        if (totalRest == 0)
        {
            rv.AddChild(MakeLabel("暂无火堆记录", 13, TextMuted));
        }
        else
        {
            rv.AddChild(MakeLabeledBarRow("锻造 (升级)", $"{r.RestSmithCount} 次 ({FormatPct(r.RestSmithCount, totalRest)})", (double)r.RestSmithCount / totalRest, GoldBright));
            rv.AddChild(MakeLabeledBarRow("休息 (回血)", $"{r.RestHealCount} 次 ({FormatPct(r.RestHealCount, totalRest)})", (double)r.RestHealCount / totalRest, WinGreen));
            if (r.RestOtherCount > 0)
            {
                rv.AddChild(MakeLabeledBarRow("其他选项", $"{r.RestOtherCount} 次 ({FormatPct(r.RestOtherCount, totalRest)})", (double)r.RestOtherCount / totalRest, AccentBlue));
            }
        }
        grid2x2.AddChild(restCard);

        // 2. Map Pathing
        PanelContainer mapCard = MakeCard(accentTop: AccentBlue);
        VBoxContainer mv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        mv.AddThemeConstantOverride("separation", 8);
        mapCard.AddChild(mv);
        int totalRooms = r.MapRoomCounts.Sum(x => x.Count);
        mv.AddChild(MakeSectionHeader("地图路线倾向", $"共 {totalRooms:N0} 层记录", AccentBlue));
        if (totalRooms == 0)
        {
            mv.AddChild(MakeLabel("暂无路线记录", 13, TextMuted));
        }
        else
        {
            foreach (NameCountRow mr in r.MapRoomCounts)
            {
                mv.AddChild(MakeLabeledBarRow(
                    NameResolver.RoomName(mr.Name),
                    $"{mr.Count} 层 ({FormatPct(mr.Count, totalRooms)})",
                    (double)mr.Count / totalRooms,
                    RoomAccent(mr.Name)));
            }
        }
        grid2x2.AddChild(mapCard);

        // 3. Shop Spending
        PanelContainer shopCard = MakeCard(accentTop: GoldPrimary);
        VBoxContainer shv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        shv.AddThemeConstantOverride("separation", 8);
        shopCard.AddChild(shv);
        int totalShop = r.ShopBuyCounts.Sum(x => x.Count);
        shv.AddChild(MakeSectionHeader("商店消费结构", $"共 {totalShop:N0} 次购买", GoldPrimary));
        if (totalShop == 0)
        {
            shv.AddChild(MakeLabel("暂无商店购买记录", 13, TextMuted));
        }
        else
        {
            foreach (NameCountRow sb in r.ShopBuyCounts)
            {
                Color c = sb.Name.Equals("Relic", StringComparison.OrdinalIgnoreCase) ? GoldBright
                    : sb.Name.Equals("Potion", StringComparison.OrdinalIgnoreCase) ? WinGreen
                    : sb.Name.Equals("Removal", StringComparison.OrdinalIgnoreCase) ? LossRed
                    : AccentBlue;
                shv.AddChild(MakeLabeledBarRow(
                    NameResolver.ShopKindName(sb.Name),
                    $"{sb.Count} 次 ({FormatPct(sb.Count, totalShop)})",
                    (double)sb.Count / totalShop,
                    c));
            }
        }
        grid2x2.AddChild(shopCard);

        // 4. Combat Card Play Mix & Top Damage Cards
        PanelContainer cbtCard = MakeCard(accentTop: AccentPurple);
        VBoxContainer cbv = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        cbv.AddThemeConstantOverride("separation", 8);
        cbtCard.AddChild(cbv);
        cbv.AddChild(MakeSectionHeader("战斗出牌构成与王牌单卡", r.TotalCardsPlayed > 0 ? $"统计 {r.CombatStatsRunCount} 局 · {r.TotalCardsPlayed:N0} 张" : "实时录制积累", AccentPurple));
        if (r.TotalCardsPlayed == 0)
        {
            cbv.AddChild(MakeLabel("暂无详细战斗统计（使用本模组进行战斗后会自动记录每张牌的输出构成）。", 13, TextMuted, wrap: true));
        }
        else
        {
            cbv.AddChild(MakeLabeledBarRow("攻击牌", FormatPct(r.TotalAttacksPlayed, r.TotalCardsPlayed), (double)r.TotalAttacksPlayed / r.TotalCardsPlayed, LossRed));
            cbv.AddChild(MakeLabeledBarRow("技能牌", FormatPct(r.TotalSkillsPlayed, r.TotalCardsPlayed), (double)r.TotalSkillsPlayed / r.TotalCardsPlayed, AccentBlue));
            cbv.AddChild(MakeLabeledBarRow("能力牌", FormatPct(r.TotalPowersPlayed, r.TotalCardsPlayed), (double)r.TotalPowersPlayed / r.TotalCardsPlayed, GoldBright));

            if (r.TopDamageCards.Count > 0)
            {
                cbv.AddChild(MakeDivider());
                int maxCardDmg = Math.Max(1, r.TopDamageCards[0].Count);
                foreach (NameCountRow dc in r.TopDamageCards.Take(8))
                {
                    cbv.AddChild(MakeLabeledBarRow(
                        NameResolver.CardName(dc.Name),
                        $"{dc.Count:N0} 伤",
                        (double)dc.Count / maxCardDmg,
                        GoldPrimary));
                }
            }
        }
        grid2x2.AddChild(cbtCard);
    }

    // ------------------------------------------------------------------
    // Tab 5: 历史对局 (History)
    // ------------------------------------------------------------------

    private void RenderHistoryTab(AggregatedReport r)
    {
        if (r.Runs.Count == 0)
        {
            PanelContainer empty = MakeCard(accentLeft: AccentAmber);
            empty.AddChild(MakeLabel("当前筛选条件下暂无历史对局。", 15, TextSub, wrap: true));
            _contentBox!.AddChild(empty);
            return;
        }
        _contentBox!.AddChild(MakeSectionHeader("历史对局档案", $"共 {r.Runs.Count} 局 · 显示最新 100 局 · 点击任意条目查看复盘", GoldPrimary));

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
            StyleBoxFlat normalBox = new StyleBoxFlat
            {
                BgColor = CardBg,
                BorderColor = outColor,
                BorderWidthLeft = 4,
                BorderWidthTop = 1,
                BorderWidthRight = 1,
                BorderWidthBottom = 1,
                ContentMarginLeft = 0,
                ContentMarginRight = 0,
                ContentMarginTop = 0,
                ContentMarginBottom = 0,
            };
            normalBox.SetCornerRadiusAll(7);
            // Subtle right/top/bottom tint while keeping crisp left status bar via separate visual frame inside or uniform border:
            normalBox.BorderColor = SubtleBorder;
            StyleBoxFlat hoverBox = new StyleBoxFlat
            {
                BgColor = CardBgElevated,
                BorderColor = GoldBorder,
                ContentMarginLeft = 0,
                ContentMarginRight = 0,
                ContentMarginTop = 0,
                ContentMarginBottom = 0,
            };
            hoverBox.SetBorderWidthAll(1);
            hoverBox.SetCornerRadiusAll(7);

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
            outPill.CustomMinimumSize = new Vector2(60, 0);
            outPill.MouseFilter = Control.MouseFilterEnum.Ignore;
            SetChildrenIgnoreMouse(outPill);
            row.AddChild(outPill);

            PanelContainer modePill = MakeBadgePill(run.IsMultiplayer ? $"联机 {run.Players.Count}人" : "单人", AccentBlue);
            modePill.MouseFilter = Control.MouseFilterEnum.Ignore;
            SetChildrenIgnoreMouse(modePill);
            row.AddChild(modePill);

            PanelContainer modPill = MakeBadgePill(run.HasModdedContent ? "模组" : "原版", run.HasModdedContent ? AccentAmber : WinGreen);
            modPill.MouseFilter = Control.MouseFilterEnum.Ignore;
            SetChildrenIgnoreMouse(modPill);
            row.AddChild(modPill);

            Label chLbl = MakeLabel(NameResolver.CharName(charId), 14, chColor, bold: true);
            chLbl.CustomMinimumSize = new Vector2(130, 0);
            chLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
            row.AddChild(chLbl);

            Label ascLbl = MakeLabel($"进阶 {run.Ascension}", 13, TextLight);
            ascLbl.CustomMinimumSize = new Vector2(68, 0);
            ascLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
            row.AddChild(ascLbl);

            Label flLbl = MakeLabel($"第 {run.Floor} 层", 13, TextSub);
            flLbl.CustomMinimumSize = new Vector2(68, 0);
            flLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
            row.AddChild(flLbl);

            if (run.HasCombatStats && mvp != null && mvp.TotalDamage > 0)
            {
                Label mvpLbl = MakeLabel($"凯瑞: {mvp.PlayerName} ({mvp.TotalDamage:N0})", 13, GoldPrimary);
                mvpLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
                row.AddChild(mvpLbl);
            }

            Control sp = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
            row.AddChild(sp);

            Label dtLbl = MakeLabel(ShortDate(run.StartedAt), 12, TextMuted);
            dtLbl.MouseFilter = Control.MouseFilterEnum.Ignore;
            row.AddChild(dtLbl);

            Label arrowLbl = MakeLabel("详情 ›", 13, GoldBright, bold: true);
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

    private static HBoxContainer MakeLabeledBarRow(string label, string valueText, double ratio, Color fill)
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
        int padH = 16,
        int padV = 14)
    {
        PanelContainer p = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        if (accentTop.HasValue || accentLeft.HasValue)
        {
            StyleBoxFlat sb = new StyleBoxFlat
            {
                BgColor = bg ?? CardBg,
                BorderColor = accentTop ?? accentLeft ?? GoldBorder,
                BorderWidthTop = accentTop.HasValue ? 3 : 1,
                BorderWidthLeft = accentLeft.HasValue ? 4 : 1,
                BorderWidthRight = 1,
                BorderWidthBottom = 1,
                ContentMarginLeft = padH,
                ContentMarginRight = padH,
                ContentMarginTop = padV,
                ContentMarginBottom = padV,
            };
            sb.SetCornerRadiusAll(8);
            p.AddThemeStyleboxOverride("panel", sb);
        }
        else
        {
            p.AddThemeStyleboxOverride("panel", MakeFlatBox(bg ?? CardBg, border ?? SubtleBorder, 1, 8, padH, padV));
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

    private static Control MakeSleekBar(double ratio, Color fill, float height = 8f)
    {
        ProgressBar pb = new ProgressBar
        {
            MinValue = 0,
            MaxValue = 100,
            Value = Math.Clamp(ratio * 100.0, 0.0, 100.0),
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(100, height),
        };
        int r = Math.Max(2, (int)MathF.Floor(height / 2f));
        StyleBoxFlat bgBox = new StyleBoxFlat { BgColor = TrackBg, BorderColor = SubtleBorder };
        bgBox.SetBorderWidthAll(1);
        bgBox.SetCornerRadiusAll(r);
        StyleBoxFlat fgBox = new StyleBoxFlat { BgColor = fill };
        fgBox.SetCornerRadiusAll(r);
        pb.AddThemeStyleboxOverride("background", bgBox);
        pb.AddThemeStyleboxOverride("fill", fgBox);
        return pb;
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

    private static string OutcomeLabel(string outcome) => outcome switch
    {
        "VICTORY" => "胜利",
        "DEFEAT" => "阵亡",
        "ABANDONED" => "放弃",
        "IN_PROGRESS" => "进行中",
        _ => "已保存/退出",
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
