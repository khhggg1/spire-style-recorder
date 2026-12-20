using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes;
using SpireAdvisor;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireStyleRecorder.Stats;
using SpireStyleRecorder.Ui;

namespace SpireStyleRecorder;

/// <summary>
/// Standalone playstyle &amp; Who-Carried stats recorder mod entry point.
/// </summary>
[ModInitializer("Init")]
public static class Entry
{
    public const string Version = "2.2.1";

    public static string ModDir = "";
    public static string DataDir = "";
    public static string ConfigPath = "";
    public static RecorderConfig Config = null!;
    internal static RecorderLoop? Loop;

    public static void Init()
    {
        try
        {
            ModDir = Path.GetDirectoryName(typeof(Entry).Assembly.Location) ?? "";
            string dataDir = Path.Combine(
                System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData),
                "SpireStyle");
            DataDir = dataDir;
            Log.Open(dataDir);

            if (IsSpireAdvisorLoaded())
            {
                Log.Warn("SpireAdvisor is also loaded; SpireStyleRecorder yielded to avoid duplicate Harmony hooks.");
                Callable.From(() => { _ = ShowYieldBanner(); }).CallDeferred();
                return;
            }

            string configPath = Path.Combine(dataDir, "config.json");
            string legacyConfigPath = Path.Combine(ModDir, "SpireStyleRecorder.config.json");
            ConfigPath = configPath;
            try
            {
                if (!File.Exists(configPath) && File.Exists(legacyConfigPath))
                {
                    Config = RecorderConfig.Load(legacyConfigPath);
                    Config.Save(configPath);
                    Log.Info($"migrated legacy config -> {configPath}");
                }
                else
                {
                    Config = RecorderConfig.Load(configPath);
                }
            }
            catch (Exception ce)
            {
                Log.Warn($"config load failed ({configPath}), using defaults: {ce.Message}");
                Config = new RecorderConfig();
                Config.Clamp();
            }

            string styleDir = string.IsNullOrWhiteSpace(Config.OutputDir) ? dataDir : Config.OutputDir;
            Log.Info($"SpireStyleRecorder {Version} init: mod={ModDir}, data={styleDir}, resetFlags={Config.ResetFlags}");

            Harmony h = new Harmony("local.spirestylerecorder");
            TryInstallPatch("SelectionCapture", () => SelectionCapture.Install(h));
            TryInstallPatch("IntentTracker", () => IntentTracker.Install(h));
            TryInstallPatch("PreviewCloneGuard", () => PreviewCloneGuard.Install(h));
            TryInstallPatch("AsyncActivityTracker", () => AsyncActivityTracker.Install(h));
            TryInstallPatch("DrawKnowledgeTracker", () => DrawKnowledgeTracker.Install(h));
            TryInstallPatch("InputLog", () => InputLog.Install(h));
            TryInstallPatch("HealTracker", () => HealTracker.Install(h));

            string drawStatus = DrawKnowledgeTracker.IsFullyInstalled
                ? $"{DrawKnowledgeTracker.PatchCount} draw knowledge"
                : $"0/{DrawKnowledgeTracker.ExpectedPatchCount} draw knowledge (DISABLED)";
            Log.Info($"read-only patches installed: {SelectionCapture.PatchCount} selection captures, intent tracker, {drawStatus}, {InputLog.PatchCount} input log, heal tracker");

            AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
            Callable.From(() => { _ = Start(styleDir); }).CallDeferred();
        }
        catch (Exception e)
        {
            Log.Error("init failed: " + e);
        }
    }

    private static bool IsSpireAdvisorLoaded()
    {
        try
        {
            foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "SpireAdvisor", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            if (Harmony.HasAnyPatches("yuuluo.spireadvisor"))
            {
                return true;
            }
        }
        catch { }
        return false;
    }

    private static void TryInstallPatch(string name, Action install)
    {
        try
        {
            install();
        }
        catch (Exception e)
        {
            Log.Error($"patch group '{name}' failed: {e}");
        }
    }

    private static async Task Start(string styleDir)
    {
        SceneTree? tree = null;
        try
        {
            tree = Engine.GetMainLoop() as SceneTree;
            for (int wait = 0; NGame.Instance == null && wait < 60 && tree != null; wait++)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            NGame game = NGame.Instance ?? throw new InvalidOperationException("NGame missing");
            await game.GameStartupComplete;

            string version = ReleaseInfoManager.Instance?.ReleaseInfo?.Version ?? "unknown";
            Labels.Detect(Config.Language);
            NameResolver.Init();

            string vocabDir = Path.Combine(ModDir, "vocab");
            FrameSource frames = new FrameSource(vocabDir, version);
            frames.SetResetFlags(Config.ResetFlags);
            Log.Info($"vocabulary 0x{frames.VocabHash:X8} catalog 0x{unchecked((uint)frames.CatalogHash):X8} effectiveResetFlags={frames.EffectiveResetFlags} game={version}");

            tree ??= (SceneTree)Engine.GetMainLoop();
            string vocabJsonPath = Path.Combine(vocabDir, "vocab.json");
            AnalyticsOverlay overlay = new AnalyticsOverlay(Config, styleDir, vocabJsonPath, tree.Root);
            MenuAndTopBarHook menuHook = new MenuAndTopBarHook(Config, overlay, tree.Root);
            Loop = new RecorderLoop(Config, styleDir, version, frames, overlay, menuHook, tree.Root);
            overlay.OnLanguageChanged += () =>
            {
                menuHook.RefreshLabels();
                Loop?.RefreshBadgeText();
            };

            tree.Root.TreeExiting += Shutdown;
            tree.Connect(SceneTree.SignalName.ProcessFrame, Callable.From(Loop.OnFrame));
            Log.Info($"SpireStyleRecorder v{Version} started");
        }
        catch (Exception e)
        {
            Log.Error("start failed: " + e);
        }
    }

    private static async Task ShowYieldBanner()
    {
        try
        {
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            for (int wait = 0; NGame.Instance == null && wait < 60 && tree != null; wait++)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            if (tree?.Root == null)
            {
                return;
            }
            CanvasLayer layer = new CanvasLayer { Layer = 85, Name = "SpireStyleYieldNotice" };
            PanelContainer panel = new PanelContainer
            {
                Position = new Vector2(18, 136),
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            StyleBoxFlat box = new StyleBoxFlat
            {
                BgColor = new Color(0.18f, 0.12f, 0.04f, 0.88f),
                BorderColor = new Color(0.95f, 0.72f, 0.25f, 0.95f),
            };
            box.SetBorderWidthAll(1);
            box.SetCornerRadiusAll(6);
            box.SetContentMarginAll(10);
            panel.AddThemeStyleboxOverride("panel", box);
            Labels.Detect("auto");
            Label lbl = new Label
            {
                Text = Labels.Chinese
                    ? "SpireStyleRecorder 已避让：检测到 SpireAdvisor 正在启用。\n录个人风格与战绩请在 设置->Mods 中单独开启 SpireStyleRecorder。"
                    : "SpireStyleRecorder yielded: SpireAdvisor is also enabled.\nTo record playstyle & stats, enable SpireStyleRecorder alone in Settings -> Mods.",
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            lbl.AddThemeColorOverride("font_color", new Color(1.0f, 0.93f, 0.75f));
            lbl.AddThemeFontSizeOverride("font_size", 13);
            panel.AddChild(lbl);
            layer.AddChild(panel);
            tree.Root.AddChild(layer);

            await tree.ToSignal(tree.CreateTimer(12.0), SceneTreeTimer.SignalName.Timeout);
            if (GodotObject.IsInstanceValid(layer))
            {
                layer.QueueFree();
            }
        }
        catch { }
    }

    public static void Shutdown()
    {
        try
        {
            Loop?.Dispose();
            Loop = null;
        }
        catch { }
    }
}
