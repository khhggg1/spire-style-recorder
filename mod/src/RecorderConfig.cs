using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpireStyleRecorder;

public sealed class RecorderConfig
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
    [JsonPropertyName("language")] public string Language { get; set; } = "auto";
    [JsonPropertyName("scan_interval_ms")] public int ScanIntervalMs { get; set; } = 100;
    [JsonPropertyName("reset_flags")] public int ResetFlags { get; set; } = 134216475;
    [JsonPropertyName("save_frames")] public bool SaveFrames { get; set; } = true;
    [JsonPropertyName("save_auto_steps")] public bool SaveAutoSteps { get; set; } = false;
    [JsonPropertyName("record_multiplayer")] public bool RecordMultiplayer { get; set; } = true;
    [JsonPropertyName("auto_open_recap_on_gameover")] public bool AutoOpenRecapOnGameOver { get; set; } = true;
    [JsonPropertyName("include_vanilla_history")] public bool IncludeVanillaHistory { get; set; } = true;
    [JsonPropertyName("default_vanilla_only")] public bool DefaultVanillaOnly { get; set; } = false;
    [JsonPropertyName("show_indicator")] public bool ShowIndicator { get; set; } = true;
    [JsonPropertyName("show_main_menu_button")] public bool ShowMainMenuButton { get; set; } = true;
    [JsonPropertyName("show_topbar_button")] public bool ShowTopbarButton { get; set; } = true;
    [JsonPropertyName("recap_key")] public string RecapKey { get; set; } = "F7";
    [JsonPropertyName("toggle_indicator_key")] public string ToggleIndicatorKey { get; set; } = "F12";
    [JsonPropertyName("badge_x")] public float BadgeX { get; set; } = -1f;
    [JsonPropertyName("badge_y")] public float BadgeY { get; set; } = -1f;
    [JsonPropertyName("telemetry_enabled")] public bool TelemetryEnabled { get; set; } = false;
    [JsonPropertyName("telemetry_prompted")] public bool TelemetryPrompted { get; set; } = false;
    [JsonPropertyName("telemetry_only_vanilla")] public bool TelemetryOnlyVanilla { get; set; } = true;
    [JsonPropertyName("telemetry_endpoint")] public string TelemetryEndpoint { get; set; } = "https://spire-style-telemetry.spire-style-hub.workers.dev";
    [JsonPropertyName("telemetry_client_id")] public string TelemetryClientId { get; set; } = "";
    [JsonPropertyName("output_dir")] public string OutputDir { get; set; } = "";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public void Clamp()
    {
        Language = SpireAdvisor.Config.NormalizeLanguage(Language);
        ScanIntervalMs = Math.Clamp(ScanIntervalMs, 30, 1000);
        if (ResetFlags <= 0)
        {
            ResetFlags = 134216475;
        }
        RecapKey = string.IsNullOrWhiteSpace(RecapKey) ? "F7" : RecapKey.Trim();
        ToggleIndicatorKey = string.IsNullOrWhiteSpace(ToggleIndicatorKey) ? "F12" : ToggleIndicatorKey.Trim();
        TelemetryEndpoint = (TelemetryEndpoint ?? "").Trim();
        if (string.IsNullOrWhiteSpace(TelemetryClientId) || TelemetryClientId.Length < 8)
        {
            TelemetryClientId = Guid.NewGuid().ToString("N");
        }
        OutputDir = OutputDir?.Trim() ?? "";
    }

    public static RecorderConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            RecorderConfig c = new RecorderConfig();
            c.Clamp();
            c.Save(path);
            return c;
        }
        RecorderConfig loaded = JsonSerializer.Deserialize<RecorderConfig>(File.ReadAllText(path))
            ?? throw new InvalidDataException("empty config " + path);
        loaded.Clamp();
        return loaded;
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOpts));
        File.Move(tmp, path, overwrite: true);
    }
}
