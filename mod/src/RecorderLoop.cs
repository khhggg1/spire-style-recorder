using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;
using SpireStyleRecorder.Stats;
using SpireStyleRecorder.Telemetry;
using SpireStyleRecorder.Ui;

namespace SpireStyleRecorder;

internal sealed class RecorderLoop : IDisposable
{
    private readonly RecorderConfig _cfg;
    private readonly string _soloRunsDir;
    private readonly string _coopRunsDir;
    private readonly string _gameVersion;
    private readonly FrameSource _frames;
    private readonly Scanner _scanner;
    private readonly StyleWriter _writer;
    private readonly CombatStatsTracker _combatStats;
    private readonly AnalyticsOverlay _overlay;
    private readonly MenuAndTopBarHook _menuHook;
    private readonly Key _toggleKey;
    private readonly Key _recapKey;

    private CanvasLayer? _layer;
    private PanelContainer? _badgePanel;
    private Label? _badgeLabel;
    private StyleBoxFlat? _badgeNormalBox;
    private StyleBoxFlat? _badgeHoverBox;
    private bool _draggingBadge;
    private Vector2 _dragOffset;
    private bool _badgePositionInitialized;
    private bool _indicatorVisible;
    private bool _toggleDown;
    private bool _recapDown;
    private bool _escDown;

    private ulong _lastScanMs;
    private ulong _lastLiveUiMs;
    private int _lastEpisode = -1;
    private int _coopEpisodeCounter;
    private int _serial;
    private int _step;
    private int _autoSteps;
    private int _prevAction = -1;
    private int _prevStepId = -1;
    private ulong _lastHash;
    private bool _skipNextStepIncrement;

    private bool _askedOpen;
    private ulong _askedHash;
    private int _askedStep = -1;
    private DecisionKind _askedKind;
    private readonly List<LegalAction> _asked = new();
    private readonly List<string> _askedLabels = new();
    private JsonArray? _askedCandidates;
    private JsonObject? _askedContext;
    private byte[]? _askedFrame;
    private CardSelectBuilder? _askedSelection;
    private int[] _askedPicked = Array.Empty<int>();
    private double _askedShownAtMs;

    private ScanState _shownState = ScanState.NoRun;
    private bool _shownMapPeek;

    private string? _activeRunId;
    private string? _activeRunDir;
    private RunState? _activeRunState;
    private bool _activeIsCoop;
    private DateTimeOffset _runStartedAt;
    private int _maxFloorSeen = -1;
    private int _attempt = 1;
    private int _humanSteps;
    private int _unmatchedSteps;
    private int _lastMetaFloor = -1;

    public RunContext? CurrentRunContext => _scanner.Context;

    public RunContext? CurrentRunContextFromHook => _scanner.EnsureRunContext(fromHook: true);

    public RecorderLoop(
        RecorderConfig cfg,
        string styleDataDir,
        string gameVersion,
        FrameSource frames,
        AnalyticsOverlay overlay,
        MenuAndTopBarHook menuHook,
        Node root)
    {
        _cfg = cfg;
        string baseOut = string.IsNullOrWhiteSpace(cfg.OutputDir) ? styleDataDir : cfg.OutputDir;
        _soloRunsDir = Path.Combine(baseOut, "runs");
        _coopRunsDir = Path.Combine(baseOut, "multiplayer_runs");
        _gameVersion = gameVersion;
        _frames = frames;
        _scanner = new Scanner(frames);
        _writer = new StyleWriter();
        _combatStats = new CombatStatsTracker();
        HealTracker.Attach(_combatStats);
        _overlay = overlay;
        _menuHook = menuHook;
        _indicatorVisible = cfg.ShowIndicator;
        _toggleKey = Enum.TryParse(cfg.ToggleIndicatorKey, ignoreCase: true, out Key k1) ? k1 : Key.F12;
        _recapKey = Enum.TryParse(cfg.RecapKey, ignoreCase: true, out Key k2) ? k2 : Key.F7;
        BuildIndicator(root);
    }

    private static string T(string zh, string en) => Labels.Chinese ? zh : en;

    private void BuildIndicator(Node root)
    {
        try
        {
            _layer = new CanvasLayer { Layer = 80, Name = "SpireStyleRecorderBadge" };
            _badgePanel = new PanelContainer
            {
                MouseFilter = Control.MouseFilterEnum.Stop,
                MouseDefaultCursorShape = Control.CursorShape.Move,
                TooltipText = T("按住左键可拖动位置（F12 隐藏/显示）", "Left-drag to move (F12 to toggle)"),
                Visible = _indicatorVisible,
            };
            _badgeNormalBox = new StyleBoxFlat
            {
                BgColor = new Color(0.068f, 0.094f, 0.155f, 0.80f),
                BorderColor = new Color(0.28f, 0.88f, 0.64f, 0.50f),
                ShadowSize = 10,
                ShadowColor = new Color(0f, 0f, 0f, 0.36f),
                ShadowOffset = new Vector2(0f, 3f),
                ContentMarginLeft = 14,
                ContentMarginRight = 14,
                ContentMarginTop = 7,
                ContentMarginBottom = 7,
                AntiAliasing = true,
            };
            _badgeNormalBox.SetBorderWidthAll(1);
            _badgeNormalBox.SetCornerRadiusAll(18);

            _badgeHoverBox = new StyleBoxFlat
            {
                BgColor = new Color(0.110f, 0.148f, 0.232f, 0.92f),
                BorderColor = new Color(0.95f, 0.80f, 0.44f, 0.78f),
                ShadowSize = 14,
                ShadowColor = new Color(0.95f, 0.80f, 0.44f, 0.18f),
                ShadowOffset = new Vector2(0f, 4f),
                ContentMarginLeft = 14,
                ContentMarginRight = 14,
                ContentMarginTop = 7,
                ContentMarginBottom = 7,
                AntiAliasing = true,
            };
            _badgeHoverBox.SetBorderWidthAll(1);
            _badgeHoverBox.SetCornerRadiusAll(18);

            _badgePanel.AddThemeStyleboxOverride("panel", _badgeNormalBox);
            _badgePanel.MouseEntered += () =>
            {
                if (_badgePanel != null && GodotObject.IsInstanceValid(_badgePanel) && _badgeHoverBox != null)
                {
                    _badgePanel.AddThemeStyleboxOverride("panel", _badgeHoverBox);
                }
            };
            _badgePanel.MouseExited += () =>
            {
                if (!_draggingBadge && _badgePanel != null && GodotObject.IsInstanceValid(_badgePanel) && _badgeNormalBox != null)
                {
                    _badgePanel.AddThemeStyleboxOverride("panel", _badgeNormalBox);
                }
            };
            _badgePanel.GuiInput += OnBadgeGuiInput;

            _badgeLabel = new Label
            {
                Text = T("● 风格录制已就绪", "● Style Recorder Ready"),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _badgeLabel.AddThemeColorOverride("font_color", new Color(0.86f, 0.96f, 0.90f));
            _badgeLabel.AddThemeFontSizeOverride("font_size", 13);
            if (NameResolver.BodyFont != null)
            {
                _badgeLabel.AddThemeFontOverride("font", NameResolver.BodyFont);
            }
            _badgePanel.AddChild(_badgeLabel);
            _layer.AddChild(_badgePanel);
            root.AddChild(_layer);

            ApplyInitialBadgePosition();
        }
        catch (Exception e)
        {
            Log.Warn("indicator setup failed: " + e.Message);
        }
    }

    private void ApplyInitialBadgePosition()
    {
        if (_badgePanel == null || !GodotObject.IsInstanceValid(_badgePanel))
        {
            return;
        }
        Vector2 vp = _badgePanel.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        if (vp.X > 100f)
        {
            _badgePositionInitialized = true;
        }
        else
        {
            vp = new Vector2(1920f, 1080f);
        }

        Vector2 desired = (_cfg.BadgeX >= 0f && _cfg.BadgeY >= 0f)
            ? new Vector2(_cfg.BadgeX, _cfg.BadgeY)
            : new Vector2(MathF.Max(520f, vp.X * 0.56f), 14f);
        _badgePanel.Position = ClampBadgePosition(desired);
    }

    private Vector2 ClampBadgePosition(Vector2 pos)
    {
        if (_badgePanel == null || !GodotObject.IsInstanceValid(_badgePanel))
        {
            return pos;
        }
        Vector2 vp = _badgePanel.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        if (vp.X <= 100f || vp.Y <= 100f)
        {
            vp = new Vector2(1920f, 1080f);
        }
        Vector2 sz = _badgePanel.Size;
        if (sz.X <= 1f || sz.Y <= 1f)
        {
            sz = new Vector2(220f, 34f);
        }
        float x = Math.Clamp(pos.X, 4f, MathF.Max(4f, vp.X - sz.X - 4f));
        float y = Math.Clamp(pos.Y, 4f, MathF.Max(4f, vp.Y - sz.Y - 4f));
        return new Vector2(x, y);
    }

    private void OnBadgeGuiInput(Godot.InputEvent ev)
    {
        if (_badgePanel == null || !GodotObject.IsInstanceValid(_badgePanel))
        {
            return;
        }
        Vector2 mousePos = _badgePanel.GetViewport()?.GetMousePosition() ?? Vector2.Zero;
        if (ev is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                _draggingBadge = true;
                _dragOffset = mousePos - _badgePanel.Position;
                if (_badgeHoverBox != null)
                {
                    _badgePanel.AddThemeStyleboxOverride("panel", _badgeHoverBox);
                }
                _badgePanel.AcceptEvent();
            }
            else if (_draggingBadge)
            {
                _draggingBadge = false;
                _badgePanel.Position = ClampBadgePosition(mousePos - _dragOffset);
                if (_badgeNormalBox != null)
                {
                    _badgePanel.AddThemeStyleboxOverride("panel", _badgeNormalBox);
                }
                _cfg.BadgeX = MathF.Round(_badgePanel.Position.X);
                _cfg.BadgeY = MathF.Round(_badgePanel.Position.Y);
                try
                {
                    if (!string.IsNullOrEmpty(Entry.ConfigPath))
                    {
                        _cfg.Save(Entry.ConfigPath);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("save badge position failed: " + ex.Message);
                }
                _badgePanel.AcceptEvent();
            }
        }
        else if (ev is InputEventMouseMotion && _draggingBadge)
        {
            _badgePanel.Position = ClampBadgePosition(mousePos - _dragOffset);
            _badgePanel.AcceptEvent();
        }
    }

    public void OnFrame()
    {
        if (!_badgePositionInitialized)
        {
            ApplyInitialBadgePosition();
        }

        bool pressedToggle = Input.IsKeyPressed(_toggleKey);
        if (pressedToggle && !_toggleDown)
        {
            _indicatorVisible = !_indicatorVisible;
            if (_badgePanel != null && GodotObject.IsInstanceValid(_badgePanel))
            {
                _badgePanel.Visible = _indicatorVisible;
            }
        }
        _toggleDown = pressedToggle;

        bool pressedRecap = Input.IsKeyPressed(_recapKey);
        if (pressedRecap && !_recapDown)
        {
            _overlay.Toggle(_activeRunState != null);
        }
        _recapDown = pressedRecap;

        bool pressedEsc = Input.IsKeyPressed(Key.Escape);
        if (pressedEsc && !_escDown && _overlay.Visible)
        {
            _overlay.Close();
        }
        _escDown = pressedEsc;

        bool inRun = _activeRunState != null || (RunManager.Instance?.IsInProgress == true && RunManager.Instance?.HasRunEnded != true);
        _menuHook.Sync(inRun);

        if (!_cfg.Enabled)
        {
            return;
        }
        ulong nowMs = Time.GetTicksMsec();
        if (nowMs - _lastScanMs < (ulong)_cfg.ScanIntervalMs)
        {
            return;
        }
        _lastScanMs = nowMs;

        try
        {
            Step(nowMs);
        }
        catch (Exception e)
        {
            Log.Error("recorder loop error: " + e);
        }
    }

    private void Step(double nowMs)
    {
        ScanResult r = _scanner.Scan();
        if (r.State == ScanState.Multiplayer)
        {
            HandleMultiplayerTick(nowMs);
            return;
        }

        if (r.State == ScanState.NoRun)
        {
            if (_activeRunDir != null)
            {
                FinalizeRun(r.Note);
            }
            ResetScanState();
            _shownState = r.State;
            UpdateBadge(T("● 风格录制已就绪", "● Style Recorder Ready"));
            return;
        }

        if (r.State == ScanState.Busy)
        {
            if (_activeRunState != null && _activeRunId != null)
            {
                _combatStats.Tick(_activeRunState, _activeRunId, _gameVersion, _frames.Vocab);
                MaybeRefreshLiveOverlay(nowMs);
            }
            return;
        }

        Decision d = r.Decision;
        RunState? run = d.Episode?.Run ?? RunManager.Instance?.DebugOnlyGetState();
        if (run == null || run.Players.Count != 1)
        {
            return;
        }

        int episode = _scanner.Episode;
        if (episode != _lastEpisode || !ReferenceEquals(run, _activeRunState))
        {
            if (_activeRunDir != null)
            {
                FinalizeRun("new_episode");
            }
            ResetScanState();
            _lastEpisode = episode;
            BeginRun(run, episode, isCoop: false);
        }

        if (_activeRunId != null)
        {
            _combatStats.Tick(run, _activeRunId, _gameVersion, _frames.Vocab);
            MaybeRefreshLiveOverlay(nowMs);
        }

        if (run.TotalFloor < _maxFloorSeen && _maxFloorSeen >= 0)
        {
            _attempt++;
            Log.Info($"detected floor rollback ({_maxFloorSeen} -> {run.TotalFloor}), attempt={_attempt}");
        }
        _maxFloorSeen = Math.Max(_maxFloorSeen, run.TotalFloor);

        bool isMapPeek = r.State == ScanState.Ask
            && d.Kind == DecisionKind.Map
            && (r.MapPeek || (_askedOpen && _askedKind != DecisionKind.Map && InputLog.Events.Count == 0));
        int encodedStep = (_skipNextStepIncrement && r.State == ScanState.Ask && !isMapPeek && _step > 0) ? _step : _step + 1;
        byte[] frame = _frames.Encode(d, episode, encodedStep, _autoSteps);
        ulong hash = FrameSource.ContentHash(frame);

        if (hash == _lastHash)
        {
            if (_askedOpen && _shownState == ScanState.Ask && !_shownMapPeek && InputLog.Events.Count > 0)
            {
                InputLog.PruneUnmatched(_asked);
            }
            return;
        }

        bool uiConfirmHold = r.State == ScanState.Auto && r.UiOnly;
        bool returnToAsked = r.State == ScanState.Ask && !isMapPeek && _askedOpen && hash == _askedHash && InputLog.Events.Count == 0;
        bool holdAsked = uiConfirmHold || isMapPeek || returnToAsked;
        if (returnToAsked && _askedStep > 0 && encodedStep != _askedStep)
        {
            frame = _frames.Encode(d, episode, _askedStep, _autoSteps);
        }

        _lastHash = hash;
        if (!holdAsked)
        {
            ResolvePrevious(r, nowMs);
        }

        _shownState = r.State;
        _shownMapPeek = isMapPeek;

        List<string> labels = new List<string>(d.Actions.Count);
        for (int i = 0; i < d.Actions.Count; i++)
        {
            labels.Add(Labels.Of(d, i));
        }

        bool advanceAsk = r.State == ScanState.Ask && !isMapPeek && !returnToAsked;
        _serial++;
        if (advanceAsk)
        {
            if (_skipNextStepIncrement && _step > 0)
            {
                _skipNextStepIncrement = false;
            }
            else
            {
                _step++;
                _skipNextStepIncrement = false;
            }
            _autoSteps = 0;
            _asked.Clear();
            _asked.AddRange(d.Actions);
            _askedLabels.Clear();
            _askedLabels.AddRange(labels);
            _askedKind = d.Kind;
            _askedSelection = d.Kind == DecisionKind.CardSelect ? r.Selection : null;
            _askedPicked = r.Selection != null ? (int[])r.Selection.Context.OptionPicked.Clone() : Array.Empty<int>();
            _askedHash = hash;
            _askedStep = _step;
            _askedOpen = true;
            _askedShownAtMs = nowMs;
            _askedFrame = _cfg.SaveFrames ? (byte[])frame.Clone() : null;
            _askedContext = GameSnapshot.BuildStepContext(run, run.Players[0], d);
            _askedCandidates = GameSnapshot.BuildCandidates(d, labels);
            _prevAction = -1;
            _prevStepId = -1;
        }
        else
        {
            if (r.State == ScanState.Auto && !r.UiOnly)
            {
                _autoSteps++;
                if (_cfg.SaveAutoSteps && _activeRunDir != null)
                {
                    RecordAutoStep(run, d, labels, frame);
                }
            }
        }

        if (_activeRunDir != null && run.TotalFloor != _lastMetaFloor)
        {
            _lastMetaFloor = run.TotalFloor;
            SyncPeriodicSnapshot(run);
        }
    }

    private void HandleMultiplayerTick(double nowMs)
    {
        if (!_cfg.RecordMultiplayer)
        {
            if (_activeRunDir != null)
            {
                FinalizeRun("multiplayer");
            }
            ResetScanState();
            _shownState = ScanState.Multiplayer;
            UpdateBadge(T("● 联机录制已关闭", "● Co-op Recording Off"));
            return;
        }

        RunManager? rm = RunManager.Instance;
        RunState? run = rm?.DebugOnlyGetState();
        if (rm == null || run == null || run.Players.Count <= 1)
        {
            return;
        }

        bool gameOver = rm.HasRunEnded || NOverlayStack.Instance?.Peek() is NGameOverScreen;
        if (gameOver)
        {
            if (_activeRunDir != null)
            {
                FinalizeRun("game over");
            }
            ResetScanState();
            _shownState = ScanState.NoRun;
            return;
        }

        if (!ReferenceEquals(run, _activeRunState))
        {
            if (_activeRunDir != null)
            {
                FinalizeRun("new_episode");
            }
            ResetScanState();
            _coopEpisodeCounter++;
            BeginRun(run, _coopEpisodeCounter, isCoop: true);
        }

        _shownState = ScanState.Multiplayer;
        if (_activeRunId != null)
        {
            WinHistory.Fill(run, _scanner.Counters);
            _combatStats.Tick(run, _activeRunId, _gameVersion, _frames.Vocab);
            MaybeRefreshLiveOverlay(nowMs);
            if (run.TotalFloor != _lastMetaFloor)
            {
                _lastMetaFloor = run.TotalFloor;
                SyncPeriodicSnapshot(run);
            }
        }
        UpdateBadge(T(
            $"● 联机录制中 ({run.Players.Count}人 · 第{run.TotalFloor}层)",
            $"● Co-op ({run.Players.Count}P · Floor {run.TotalFloor})"));
    }

    private void MaybeRefreshLiveOverlay(double nowMs)
    {
        if (!_overlay.Visible || (ulong)nowMs - _lastLiveUiMs < 800)
        {
            return;
        }
        _lastLiveUiMs = (ulong)nowMs;
        if (_activeRunState != null)
        {
            _overlay.SetLiveSummary(_combatStats.BuildSummary(_activeRunState, "IN_PROGRESS", _runStartedAt, _frames.Vocab));
        }
    }

    private void SyncPeriodicSnapshot(RunState run)
    {
        if (_activeRunDir == null || _activeRunId == null)
        {
            return;
        }
        JsonObject meta = GameSnapshot.BuildRunMeta(
            _activeRunId,
            _gameVersion,
            _frames.VocabHash,
            _frames.EffectiveResetFlags,
            run,
            _scanner.Counters,
            "IN_PROGRESS",
            _runStartedAt,
            _humanSteps,
            _unmatchedSteps,
            _attempt,
            lastStepId: _step,
            lastSerial: _serial);
        _writer.UpdateMeta(_activeRunDir, meta);
        WhoCarriedSummary wc = _combatStats.BuildSummary(run, "IN_PROGRESS", _runStartedAt, _frames.Vocab);
        _writer.WriteWhoCarried(_activeRunDir, wc);
        _overlay.SetLiveSummary(wc);
    }

    private sealed record ResumableRun(
        string RunId,
        string RunDir,
        DateTimeOffset StartedAt,
        int HumanSteps,
        int UnmatchedSteps,
        int LastStepId,
        int LastSerial,
        int Attempts,
        int LastFloor,
        WhoCarriedSummary? WhoCarried);

    private static readonly JsonSerializerOptions ResumeJsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static ResumableRun? TryFindResumableRun(string baseDir, string seed, string ch, int ascension)
    {
        if (string.IsNullOrWhiteSpace(seed) || !Directory.Exists(baseDir))
        {
            return null;
        }
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(baseDir)
                         .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d))
                         .Take(20))
            {
                string metaPath = Path.Combine(dir, "meta.json");
                if (!File.Exists(metaPath))
                {
                    continue;
                }
                try
                {
                    using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(metaPath));
                    JsonElement root = doc.RootElement;
                    string savedSeed = root.TryGetProperty("seed", out var sEl) ? (sEl.GetString() ?? "") : "";
                    if (!string.Equals(savedSeed.Trim(), seed.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    string savedChar = root.TryGetProperty("character", out var cEl) ? (cEl.GetString() ?? "") : "";
                    if (!string.Equals(savedChar.Trim(), ch, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    int savedAsc = root.TryGetProperty("ascension", out var aEl) && aEl.TryGetInt32(out int av) ? av : -1;
                    if (savedAsc != ascension)
                    {
                        continue;
                    }
                    string outcome = root.TryGetProperty("outcome", out var oEl) ? (oEl.GetString() ?? "") : "";
                    if (!string.Equals(outcome, "SAVED_OR_EXITED", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(outcome, "IN_PROGRESS", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string runId = root.TryGetProperty("run_id", out var rEl) && !string.IsNullOrWhiteSpace(rEl.GetString())
                        ? rEl.GetString()!
                        : Path.GetFileName(dir);
                    DateTimeOffset startedAt = DateTimeOffset.Now;
                    if (root.TryGetProperty("started_at", out var stEl) && DateTimeOffset.TryParse(stEl.GetString(), out var parsedDt))
                    {
                        startedAt = parsedDt;
                    }
                    int humanSteps = root.TryGetProperty("human_steps", out var hsEl) && hsEl.TryGetInt32(out int hs) ? Math.Max(0, hs) : 0;
                    int unmatchedSteps = root.TryGetProperty("unmatched_steps", out var usEl) && usEl.TryGetInt32(out int us) ? Math.Max(0, us) : 0;
                    int lastStepId = root.TryGetProperty("last_step_id", out var lsEl) && lsEl.TryGetInt32(out int ls) ? Math.Max(0, ls) : 0;
                    int lastSerial = root.TryGetProperty("last_serial", out var lrEl) && lrEl.TryGetInt32(out int lr) ? Math.Max(0, lr) : 0;
                    int attempts = root.TryGetProperty("attempts", out var atEl) && atEl.TryGetInt32(out int at) ? Math.Max(1, at) : 1;
                    int lastFloor = root.TryGetProperty("floor", out var flEl) && flEl.TryGetInt32(out int fl) ? fl : 0;

                    if (lastStepId <= 0)
                    {
                        lastStepId = Math.Max(humanSteps + unmatchedSteps, FindMaxFrameStep(dir));
                    }

                    WhoCarriedSummary? wc = null;
                    string wcPath = Path.Combine(dir, "who_carried.json");
                    if (File.Exists(wcPath))
                    {
                        try
                        {
                            wc = JsonSerializer.Deserialize<WhoCarriedSummary>(File.ReadAllText(wcPath), ResumeJsonOpts);
                        }
                        catch { }
                    }

                    return new ResumableRun(
                        runId,
                        dir,
                        startedAt,
                        humanSteps,
                        unmatchedSteps,
                        lastStepId,
                        lastSerial,
                        attempts,
                        lastFloor,
                        wc);
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    private static int FindMaxFrameStep(string runDir)
    {
        int max = 0;
        try
        {
            string framesDir = Path.Combine(runDir, "frames");
            if (!Directory.Exists(framesDir))
            {
                return 0;
            }
            foreach (string file in Directory.EnumerateFiles(framesDir, "*.bin"))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                if (int.TryParse(name, out int step) && step > max)
                {
                    max = step;
                }
            }
        }
        catch { }
        return max;
    }

    private void BeginRun(RunState run, int episode, bool isCoop)
    {
        _writer.Flush();

        _activeRunState = run;
        _activeIsCoop = isCoop;
        _lastMetaFloor = run.TotalFloor;

        string ch = Labels.NormalizeCharacterId(run.Players[0].Character?.Id?.Entry);
        if (string.IsNullOrEmpty(ch))
        {
            ch = "UNKNOWN";
        }
        string seed = GameSnapshot.GetRunSeed(run);
        string baseDir = isCoop ? _coopRunsDir : _soloRunsDir;
        ResumableRun? resumed = TryFindResumableRun(baseDir, seed, ch, run.AscensionLevel);

        if (resumed != null)
        {
            _activeRunId = resumed.RunId;
            _activeRunDir = resumed.RunDir;
            _runStartedAt = resumed.StartedAt;
            _humanSteps = resumed.HumanSteps;
            _unmatchedSteps = resumed.UnmatchedSteps;
            _step = resumed.LastStepId;
            _serial = Math.Max(resumed.LastSerial, _step);
            _attempt = Math.Max(1, resumed.Attempts) + 1;
            _maxFloorSeen = Math.Max(run.TotalFloor, resumed.LastFloor);

            if (resumed.WhoCarried != null)
            {
                _combatStats.ResumeFromSummary(run, resumed.WhoCarried, _activeRunId, _gameVersion, _frames.Vocab);
            }
            else
            {
                _combatStats.EnsureRun(run, _activeRunId, _gameVersion, _frames.Vocab);
            }

            JsonObject meta = GameSnapshot.BuildRunMeta(
                _activeRunId,
                _gameVersion,
                _frames.VocabHash,
                _frames.EffectiveResetFlags,
                run,
                _scanner.Counters,
                "IN_PROGRESS",
                _runStartedAt,
                _humanSteps,
                _unmatchedSteps,
                _attempt,
                lastStepId: _step,
                lastSerial: _serial);
            _writer.UpdateMeta(_activeRunDir, meta);
            Log.Info($"resumed {(isCoop ? "co-op" : "solo")} run after S/L (seed={seed}, steps={_humanSteps}, step={_step}, attempt={_attempt}) -> {_activeRunDir}");
        }
        else
        {
            _runStartedAt = DateTimeOffset.Now;
            _maxFloorSeen = run.TotalFloor;
            _attempt = 1;
            _humanSteps = 0;
            _unmatchedSteps = 0;
            _activeRunId = isCoop
                ? $"{_runStartedAt:yyyyMMdd_HHmmss}_COOP_{run.Players.Count}P_A{run.AscensionLevel}_{episode}"
                : $"{_runStartedAt:yyyyMMdd_HHmmss}_{ch}_A{run.AscensionLevel}_{episode}";
            _activeRunDir = Path.Combine(baseDir, _activeRunId);

            _combatStats.EnsureRun(run, _activeRunId, _gameVersion, _frames.Vocab);
            JsonObject meta = GameSnapshot.BuildRunMeta(
                _activeRunId,
                _gameVersion,
                _frames.VocabHash,
                _frames.EffectiveResetFlags,
                run,
                _scanner.Counters,
                "IN_PROGRESS",
                _runStartedAt,
                _humanSteps,
                _unmatchedSteps,
                _attempt,
                lastStepId: _step,
                lastSerial: _serial);
            _writer.StartRun(_activeRunDir, meta, withFramesDir: !isCoop);
            Log.Info($"recording {(isCoop ? "co-op" : "solo")} run started (seed={seed}) -> {_activeRunDir}");
        }

        WhoCarriedSummary wc = _combatStats.BuildSummary(run, "IN_PROGRESS", _runStartedAt, _frames.Vocab);
        _writer.WriteWhoCarried(_activeRunDir, wc);
        _overlay.SetLiveSummary(wc);
        _overlay.MarkDirty();

        UpdateBadge(isCoop
            ? T($"● 联机录制中 ({run.Players.Count}人 · 第{run.TotalFloor}层)", $"● Co-op ({run.Players.Count}P · Floor {run.TotalFloor})")
            : T($"● 风格录制中 ({NameResolver.CharName(ch)} 进阶{run.AscensionLevel}) · {_humanSteps} 步", $"● Recording ({NameResolver.CharName(ch)} A{run.AscensionLevel}) · {_humanSteps} steps"));
    }

    private void ResolvePrevious(ScanResult? now, double nowMs)
    {
        if (!_askedOpen)
        {
            InputLog.Events.Clear();
            return;
        }
        int resolvedStep = _askedStep;
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;

        int action = _askedKind == DecisionKind.CardSelect && _askedSelection != null && now != null
            ? SelectionStep(now)
            : InputLog.Match(_asked, InputLog.Events);
        InputLog.Events.Clear();

        int prevAct = _prevAction;
        int prevSt = _prevStepId;
        _prevAction = action;
        _prevStepId = action >= 0 ? resolvedStep : -1;

        if (_activeRunDir == null || _activeIsCoop)
        {
            return;
        }

        bool matched = action >= 0 && action < _asked.Count;
        if (matched)
        {
            _humanSteps++;
        }
        else
        {
            _unmatchedSteps++;
        }

        string? frameRel = _askedFrame != null ? Path.Combine("frames", $"{resolvedStep:D5}.bin").Replace('\\', '/') : null;
        JsonObject rec = new JsonObject
        {
            ["step_id"] = resolvedStep,
            ["attempt"] = _attempt,
            ["episode"] = _lastEpisode,
            ["t"] = DateTimeOffset.Now.ToString("o"),
            ["think_ms"] = (long)Math.Max(0, nowMs - _askedShownAtMs),
            ["source"] = "human",
            ["kind"] = _askedKind.ToString(),
            ["reset_flags"] = _frames.EffectiveResetFlags,
            ["prev_action"] = prevAct,
            ["prev_step_id"] = prevSt,
            ["matched"] = matched,
            ["chosen_row"] = action,
            ["chosen_verb"] = matched ? _asked[action].Verb.ToString() : null,
            ["chosen_label"] = matched && action < _askedLabels.Count ? _askedLabels[action] : null,
            ["frame_file"] = frameRel,
            ["context"] = _askedContext,
            ["candidates"] = _askedCandidates,
        };
        _writer.WriteStep(_activeRunDir, frameRel, _askedFrame, rec);

        _askedFrame = null;
        _askedContext = null;
        _askedCandidates = null;
        _askedSelection = null;

        if (_activeRunState != null)
        {
            string ch = Labels.NormalizeCharacterId(_activeRunState.Players[0].Character?.Id?.Entry);
            UpdateBadge(T(
                $"● 风格录制中 ({NameResolver.CharName(ch)} 进阶{_activeRunState.AscensionLevel}) · {_humanSteps} 步",
                $"● Recording ({NameResolver.CharName(ch)} A{_activeRunState.AscensionLevel}) · {_humanSteps} steps"));
        }
    }

    public void RefreshBadgeText()
    {
        try
        {
            if (_badgePanel != null && GodotObject.IsInstanceValid(_badgePanel))
            {
                _badgePanel.TooltipText = T("按住左键可拖动位置（F12 隐藏/显示）", "Left-drag to move (F12 to toggle)");
            }
            if (_activeRunState == null)
            {
                UpdateBadge(_shownState == ScanState.Multiplayer && !_cfg.RecordMultiplayer
                    ? T("● 联机录制已关闭", "● Co-op Recording Off")
                    : T("● 风格录制已就绪", "● Style Recorder Ready"));
                return;
            }
            if (_activeIsCoop)
            {
                UpdateBadge(T(
                    $"● 联机录制中 ({_activeRunState.Players.Count}人 · 第{_activeRunState.TotalFloor}层)",
                    $"● Co-op ({_activeRunState.Players.Count}P · Floor {_activeRunState.TotalFloor})"));
            }
            else
            {
                string ch = Labels.NormalizeCharacterId(_activeRunState.Players[0].Character?.Id?.Entry);
                UpdateBadge(T(
                    $"● 风格录制中 ({NameResolver.CharName(ch)} 进阶{_activeRunState.AscensionLevel}) · {_humanSteps} 步",
                    $"● Recording ({NameResolver.CharName(ch)} A{_activeRunState.AscensionLevel}) · {_humanSteps} steps"));
            }
        }
        catch { }
    }

    private void RecordAutoStep(RunState run, Decision d, List<string> labels, byte[] frame)
    {
        if (_activeRunDir == null || _activeIsCoop)
        {
            return;
        }
        string? frameRel = _cfg.SaveFrames ? Path.Combine("frames", $"auto_{_serial:D5}.bin").Replace('\\', '/') : null;
        JsonObject rec = new JsonObject
        {
            ["step_id"] = _step,
            ["attempt"] = _attempt,
            ["episode"] = _lastEpisode,
            ["t"] = DateTimeOffset.Now.ToString("o"),
            ["think_ms"] = 0,
            ["source"] = "auto_single",
            ["kind"] = d.Kind.ToString(),
            ["reset_flags"] = _frames.EffectiveResetFlags,
            ["prev_action"] = -1,
            ["prev_step_id"] = -1,
            ["matched"] = d.Actions.Count == 1,
            ["chosen_row"] = d.Actions.Count > 0 ? 0 : -1,
            ["chosen_verb"] = d.Actions.Count > 0 ? d.Actions[0].Verb.ToString() : null,
            ["chosen_label"] = labels.Count > 0 ? labels[0] : null,
            ["frame_file"] = frameRel,
            ["context"] = GameSnapshot.BuildStepContext(run, run.Players[0], d),
            ["candidates"] = GameSnapshot.BuildCandidates(d, labels),
        };
        _writer.WriteStep(_activeRunDir, frameRel, _cfg.SaveFrames ? (byte[])frame.Clone() : null, rec);
    }

    private void FinalizeRun(string reason)
    {
        if (_activeRunDir == null || _activeRunState == null)
        {
            return;
        }
        if (_askedOpen)
        {
            ResolvePrevious(null, Time.GetTicksMsec());
        }
        RunState run = _activeRunState;
        string outcome = DetermineOutcome(run, reason);
        JsonObject meta = GameSnapshot.BuildRunMeta(
            _activeRunId!,
            _gameVersion,
            _frames.VocabHash,
            _frames.EffectiveResetFlags,
            run,
            _scanner.Counters,
            outcome,
            _runStartedAt,
            _humanSteps,
            _unmatchedSteps,
            _attempt,
            lastStepId: _step,
            lastSerial: _serial);
        _writer.UpdateMeta(_activeRunDir, meta);

        WhoCarriedSummary finalSummary = _combatStats.BuildSummary(run, outcome, _runStartedAt, _frames.Vocab);
        _writer.WriteWhoCarried(_activeRunDir, finalSummary);
        _overlay.SetLiveSummary(finalSummary);
        _overlay.MarkDirty();

        Log.Info($"recording run finalized ({outcome}, coop={_activeIsCoop}, steps={_humanSteps}) -> {_activeRunDir}");

        if (outcome is "VICTORY" or "DEFEAT" or "ABANDONED" && reason != "shutdown")
        {
            TelemetryUploader.EnqueueRun(_cfg, finalSummary, _frames.VocabHash, _humanSteps, _attempt);
        }

        if (_cfg.AutoOpenRecapOnGameOver && outcome is "VICTORY" or "DEFEAT" && reason != "shutdown")
        {
            _overlay.Open(AnalyticsOverlay.TabKind.CurrentRun, finalSummary);
        }

        _combatStats.Reset();
        _activeRunDir = null;
        _activeRunId = null;
        _activeRunState = null;
        _activeIsCoop = false;
        _maxFloorSeen = -1;
        _lastMetaFloor = -1;
    }

    private static string DetermineOutcome(RunState run, string reason)
    {
        try
        {
            RunManager? rm = RunManager.Instance;
            NGameOverScreen? gos = NOverlayStack.Instance?.Peek() as NGameOverScreen;
            RunHistory? hist = gos?._history ?? rm?.History;
            bool runEnded = gos != null || rm?.HasRunEnded == true || string.Equals(reason, "game over", StringComparison.Ordinal);

            // 1. Official RunHistory outcome takes highest precedence (distinguishes Act 3 Architect win from death)
            if (hist != null && runEnded)
            {
                if (hist.Win)
                {
                    return "VICTORY";
                }
                if (hist.WasAbandoned)
                {
                    return "ABANDONED";
                }
                return "DEFEAT";
            }

            // 2. Explicit abandon flag on RunManager
            if (rm?.IsAbandoned == true)
            {
                return "ABANDONED";
            }

            // 3. Victory room check (e.g. Act 3 Architect lowers HP to 0 as part of ending)
            if (run.CurrentRoom?.IsVictoryRoom == true && (runEnded || run.IsGameOver))
            {
                return "VICTORY";
            }

            // 4. Fallback when game over without RunHistory attached
            if (runEnded)
            {
                bool anyDead = false;
                bool allDead = run.Players.Count > 0;
                for (int i = 0; i < run.Players.Count; i++)
                {
                    if (run.Players[i].Creature.IsAlive) allDead = false;
                    else anyDead = true;
                }
                return (allDead || anyDead) ? "DEFEAT" : "VICTORY";
            }
        }
        catch { }
        return "SAVED_OR_EXITED";
    }

    private void ResetScanState()
    {
        _lastHash = 0;
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _asked.Clear();
        _askedLabels.Clear();
        _askedFrame = null;
        _askedContext = null;
        _askedCandidates = null;
        _askedSelection = null;
        _askedPicked = Array.Empty<int>();
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _step = 0;
        _autoSteps = 0;
        _skipNextStepIncrement = false;
        InputLog.Events.Clear();
    }

    private int SelectionStep(ScanResult now)
    {
        CardSelectBuilder sel = _askedSelection!;
        if (now.Selection != null && ReferenceEquals(now.Selection.Prompt, sel.Prompt))
        {
            int[] picked = now.Selection.Context.OptionPicked;
            int changed = -1;
            for (int i = 0; i < picked.Length; i++)
            {
                int diff = picked[i] - _askedPicked[i];
                if (diff == 0)
                {
                    continue;
                }
                if (diff != 1 || changed >= 0)
                {
                    return -1;
                }
                changed = i;
            }
            return changed < 0 ? -1 : FindAsked(Verb.SelectCard, changed);
        }
        if (sel.Prompt.Task == null || !sel.Prompt.Task.IsCompletedSuccessfully)
        {
            return -1;
        }
        int before = 0;
        foreach (int c in _askedPicked)
        {
            before += c;
        }
        object? result = sel.Prompt.Task.GetType().GetProperty("Result")!.GetValue(sel.Prompt.Task);
        List<CardModel> final = result switch
        {
            CardModel one => new List<CardModel> { one },
            IEnumerable<CardModel> many => new List<CardModel>(many),
            _ => new List<CardModel>(),
        };
        if (final.Count == 0)
        {
            int skip = FindAsked(Verb.Skip, -1);
            return skip >= 0 ? skip : FindAsked(Verb.Cancel, -1);
        }
        if (final.Count == before)
        {
            return FindAsked(Verb.ConfirmSelection, -1);
        }
        if (final.Count == before + 1)
        {
            foreach (CardModel c in final)
            {
                int o = sel.OrdinalOf(c);
                if (o >= 0 && _askedPicked[o] < CountIn(final, sel, o))
                {
                    return FindAsked(Verb.SelectCard, o);
                }
            }
        }
        return -1;
    }

    private int FindAsked(Verb verb, int index)
    {
        for (int i = 0; i < _asked.Count; i++)
        {
            if (_asked[i].Verb == verb && (index < 0 || _asked[i].Source.Index == index))
            {
                return i;
            }
        }
        return -1;
    }

    private static int CountIn(List<CardModel> cards, CardSelectBuilder sel, int ordinal)
    {
        int n = 0;
        foreach (CardModel c in cards)
        {
            if (sel.OrdinalOf(c) == ordinal)
            {
                n++;
            }
        }
        return n;
    }

    private void UpdateBadge(string text)
    {
        if (_badgeLabel != null && GodotObject.IsInstanceValid(_badgeLabel) && _badgeLabel.Text != text)
        {
            _badgeLabel.Text = text;
            if (!_draggingBadge && _badgePanel != null && GodotObject.IsInstanceValid(_badgePanel))
            {
                Callable.From(() =>
                {
                    if (!_draggingBadge && _badgePanel != null && GodotObject.IsInstanceValid(_badgePanel))
                    {
                        _badgePanel.Position = ClampBadgePosition(_badgePanel.Position);
                    }
                }).CallDeferred();
            }
        }
    }

    public void Dispose()
    {
        HealTracker.Attach(null);
        try
        {
            if (_activeRunDir != null)
            {
                FinalizeRun("shutdown");
            }
        }
        catch { }
        _writer.Dispose();
        try { _menuHook.Dispose(); } catch { }
        try { _overlay.Dispose(); } catch { }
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
