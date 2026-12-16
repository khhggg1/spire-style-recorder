using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SpireStyleRecorder.Stats;

public enum LocCategory
{
    Card = 0,
    Character = 1,
    Relic = 2,
    Monster = 3,
    Encounter = 4,
    Potion = 5,
    Event = 6,
    Ancient = 7,
}

/// <summary>
/// Thread-safe, Godot-free Chinese (zhs) localization index built from base/mod .pck archives
/// and loose zhs JSON files (plus live ModelDb entries registered by NameResolver).
/// </summary>
public sealed class ZhLocalizationIndex
{
    private sealed class CategoryStore
    {
        public readonly ConcurrentDictionary<string, string> Primary = new(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, string> Exact = new(StringComparer.OrdinalIgnoreCase);
        public readonly ConcurrentDictionary<string, string> Alias = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly string[] CompoundTokens =
    {
        "_CARD_",
        "_CHARACTER_",
        "_RELIC_",
        "_MONSTER_",
        "_ENCOUNTER_",
        "_EVENT_",
        "_POTION_",
    };

    private static readonly Dictionary<string, string> BuiltinCharFallbacks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IRONCLAD"] = "铁甲战士",
        ["SILENT"] = "静默猎手",
        ["DEFECT"] = "故障机器人",
        ["REGENT"] = "摄政王",
        ["NECROBINDER"] = "亡灵契约师",
        ["FOOL"] = "愚者",
        ["WATCHER"] = "观者",
        ["AUTOMATON-AUTOMATON"] = "机械人",
        ["AUTOMATON"] = "机械人",
        ["CHAMP-CHAMP"] = "第一勇士",
        ["CHAMP"] = "第一勇士",
        ["HERMIT-HERMIT"] = "亡命之徒",
        ["HERMIT"] = "亡命之徒",
        ["GUARDIAN-GUARDIAN"] = "守护者",
        ["CATFALL2-GUARDIAN_CHARACTER"] = "守护者",
        ["GUARDIAN_CHARACTER"] = "守护者",
        ["GUARDIAN"] = "守护者",
        ["HEXAGHOST-HEXAGHOST"] = "六火亡魂",
        ["HEXAGHOST"] = "六火亡魂",
        ["SLIMEBOSS-SLIMEBOSS"] = "史莱姆老大",
        ["SLIMEBOSS"] = "史莱姆老大",
        ["SNECKO-SNECKO"] = "异蛇",
        ["SNECKO"] = "异蛇",
        ["AWAKENED-AWAKENED"] = "觉醒者",
        ["AWAKENED"] = "觉醒者",
        ["HORNET_MOD_CHARACTER_HORNET_CHARACTER"] = "大黄蜂",
        ["HORNET_CHARACTER"] = "大黄蜂",
        ["HORNET"] = "大黄蜂",
        ["LEXNINJA2-LEX_NINJA2"] = "蕾忍",
        ["LEX_NINJA2"] = "蕾忍",
        ["UNKNOWN"] = "未知角色",
    };

    private static readonly Dictionary<string, string> BuiltinCharFallbacksEn = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IRONCLAD"] = "The Ironclad",
        ["SILENT"] = "The Silent",
        ["DEFECT"] = "The Defect",
        ["REGENT"] = "The Regent",
        ["NECROBINDER"] = "The Necrobinder",
        ["FOOL"] = "The Fool",
        ["WATCHER"] = "The Watcher",
        ["AUTOMATON-AUTOMATON"] = "The Automaton",
        ["AUTOMATON"] = "The Automaton",
        ["CHAMP-CHAMP"] = "The Champ",
        ["CHAMP"] = "The Champ",
        ["HERMIT-HERMIT"] = "The Hermit",
        ["HERMIT"] = "The Hermit",
        ["GUARDIAN-GUARDIAN"] = "The Guardian",
        ["CATFALL2-GUARDIAN_CHARACTER"] = "The Guardian",
        ["GUARDIAN_CHARACTER"] = "The Guardian",
        ["GUARDIAN"] = "The Guardian",
        ["HEXAGHOST-HEXAGHOST"] = "The Hexaghost",
        ["HEXAGHOST"] = "The Hexaghost",
        ["SLIMEBOSS-SLIMEBOSS"] = "Slime Boss",
        ["SLIMEBOSS"] = "Slime Boss",
        ["SNECKO-SNECKO"] = "The Snecko",
        ["SNECKO"] = "The Snecko",
        ["AWAKENED-AWAKENED"] = "The Awakened",
        ["AWAKENED"] = "The Awakened",
        ["HORNET_MOD_CHARACTER_HORNET_CHARACTER"] = "Hornet",
        ["HORNET_CHARACTER"] = "Hornet",
        ["HORNET"] = "Hornet",
        ["LEXNINJA2-LEX_NINJA2"] = "Lex Ninja",
        ["LEX_NINJA2"] = "Lex Ninja",
        ["UNKNOWN"] = "Unknown",
    };

    private readonly string _locale;
    private readonly CategoryStore[] _stores;

    public string Locale => _locale;

    public ZhLocalizationIndex(string locale = "zhs")
    {
        _locale = string.IsNullOrWhiteSpace(locale) ? "zhs" : locale.Trim().ToLowerInvariant();
        _stores = new CategoryStore[8];
        for (int i = 0; i < _stores.Length; i++)
        {
            _stores[i] = new CategoryStore();
        }
    }

    public ConcurrentDictionary<string, string> ModPckCardOwners { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int LoadedFileCount { get; private set; }

    public int TotalEntryCount
    {
        get
        {
            int total = 0;
            for (int i = 0; i < _stores.Length; i++)
            {
                total += _stores[i].Exact.Count;
            }
            return total;
        }
    }

    public void ClearPrimary()
    {
        for (int i = 0; i < _stores.Length; i++)
        {
            _stores[i].Primary.Clear();
        }
    }

    public void SetPrimary(LocCategory category, string rawId, string value)
    {
        if (string.IsNullOrWhiteSpace(rawId) || string.IsNullOrWhiteSpace(value))
        {
            return;
        }
        string cleaned = StripTags(value);
        if (string.IsNullOrEmpty(cleaned))
        {
            return;
        }
        CategoryStore store = _stores[(int)category];
        string norm = AnalyticsAggregator.NormalizeModelId(rawId).ToUpperInvariant();
        if (string.IsNullOrEmpty(norm))
        {
            return;
        }
        store.Primary[norm] = cleaned;
        RegisterAliases(store.Alias, norm, cleaned);
    }

    public static ZhLocalizationIndex LoadFromGameDir(string? gameDir, string locale = "zhs")
    {
        ZhLocalizationIndex index = new ZhLocalizationIndex(locale);
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return index;
        }

        // 1. Main vanilla archive first so baseline keys exist before mod overrides/additions
        string mainPck = Path.Combine(gameDir, "SlayTheSpire2.pck");
        if (File.Exists(mainPck))
        {
            index.LoadPck(mainPck);
        }

        // 2. Local mods directory
        string localMods = Path.Combine(gameDir, "mods");
        if (Directory.Exists(localMods))
        {
            index.ScanDirectory(localMods);
        }

        // 3. Steam Workshop directory for STS2 (appId 2868840)
        try
        {
            string workshop = Path.GetFullPath(Path.Combine(gameDir, "..", "..", "workshop", "content", "2868840"));
            if (Directory.Exists(workshop))
            {
                index.ScanDirectory(workshop);
            }
        }
        catch
        {
            // Ignore malformed path traversal on non-standard installations
        }

        return index;
    }

    private bool IsEnglish => string.Equals(_locale, "eng", StringComparison.OrdinalIgnoreCase);

    public string ResolveCharacter(string? rawId)
    {
        string norm = AnalyticsAggregator.NormalizeCharacterId(rawId);
        if (string.IsNullOrEmpty(norm))
        {
            return IsEnglish ? "Unknown" : "未知角色";
        }
        string? found = LookupCategory(LocCategory.Character, norm);
        if (!string.IsNullOrEmpty(found))
        {
            return found;
        }
        Dictionary<string, string> fallbacks = IsEnglish ? BuiltinCharFallbacksEn : BuiltinCharFallbacks;
        if (fallbacks.TryGetValue(norm, out string? fb))
        {
            return fb;
        }
        string stripped = StripPrefix(norm);
        if (!string.IsNullOrEmpty(stripped) && fallbacks.TryGetValue(stripped, out string? fb2))
        {
            return fb2;
        }
        return norm;
    }

    public string ResolveCard(string? rawId)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(rawId).ToUpperInvariant();
        if (string.IsNullOrEmpty(norm))
        {
            return "";
        }
        if (norm == "PET")
        {
            return IsEnglish ? "Summon / Pet" : "召唤物/宠物";
        }
        if (norm == "RELIC_OR_POWER")
        {
            return IsEnglish ? "Relic / Power Damage" : "遗物/能力伤害";
        }
        return LookupCategory(LocCategory.Card, norm) ?? norm;
    }

    public string ResolveRelic(string? rawId)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(rawId).ToUpperInvariant();
        if (string.IsNullOrEmpty(norm))
        {
            return "";
        }
        return LookupCategory(LocCategory.Relic, norm) ?? norm;
    }

    public string ResolvePotion(string? rawId)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(rawId).ToUpperInvariant();
        if (string.IsNullOrEmpty(norm))
        {
            return "";
        }
        return LookupCategory(LocCategory.Potion, norm) ?? norm;
    }

    public string ResolveMonster(string? rawId)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(rawId).ToUpperInvariant();
        if (string.IsNullOrEmpty(norm) || norm == "NONE")
        {
            return "";
        }
        return LookupCategory(LocCategory.Monster, norm) ?? norm;
    }

    public string ResolveEncounterOrMonster(string? rawId)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(rawId).ToUpperInvariant();
        if (string.IsNullOrEmpty(norm) || norm == "NONE")
        {
            return "";
        }
        string? res = LookupCategory(LocCategory.Encounter, norm)
            ?? LookupCategory(LocCategory.Monster, norm)
            ?? LookupCategory(LocCategory.Event, norm)
            ?? LookupCategory(LocCategory.Ancient, norm);
        if (!string.IsNullOrEmpty(res))
        {
            return res;
        }
        if (norm == "KANYE_WEST_BOSS")
        {
            return IsEnglish ? "Mod Boss" : "模组首领";
        }
        return norm;
    }

    public string? LookupCategory(LocCategory category, string rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
        {
            return null;
        }
        string id = AnalyticsAggregator.NormalizeModelId(rawId).ToUpperInvariant();
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        CategoryStore store = _stores[(int)category];

        if (TryLookupExactAndAlias(store, id, out string? hit))
        {
            return hit;
        }

        // Strip dash prefix (e.g. CATFALL2-ARMORED_PROTOCOL -> ARMORED_PROTOCOL)
        int dash = id.IndexOf('-');
        if (dash >= 0 && dash + 1 < id.Length)
        {
            string afterDash = id.Substring(dash + 1);
            if (TryLookupExactAndAlias(store, afterDash, out hit))
            {
                return hit;
            }
        }

        // Strip compound mod prefix (e.g. HORNET_MOD_CARD_FOO -> FOO)
        foreach (string token in CompoundTokens)
        {
            int idx = id.IndexOf(token, StringComparison.Ordinal);
            if (idx >= 0 && idx + token.Length < id.Length)
            {
                string afterTok = id.Substring(idx + token.Length);
                if (TryLookupExactAndAlias(store, afterTok, out hit))
                {
                    return hit;
                }
            }
        }

        return null;
    }

    private static bool TryLookupExactAndAlias(CategoryStore store, string key, out string? value)
    {
        if (store.Primary.TryGetValue(key, out value))
        {
            return true;
        }
        if (store.Exact.TryGetValue(key, out value))
        {
            return true;
        }
        if (store.Alias.TryGetValue(key, out value))
        {
            return true;
        }
        value = null;
        return false;
    }

    private void ScanDirectory(string rootDir)
    {
        try
        {
            foreach (string pck in Directory.EnumerateFiles(rootDir, "*.pck", SearchOption.AllDirectories))
            {
                LoadPck(pck);
            }
        }
        catch
        {
            // Ignore unreadable folders
        }

        try
        {
            foreach (string jsonPath in Directory.EnumerateFiles(rootDir, "*.json", SearchOption.AllDirectories))
            {
                string normPath = jsonPath.Replace('\\', '/').ToLowerInvariant();
                if (!normPath.Contains($"/{_locale}/", StringComparison.Ordinal))
                {
                    continue;
                }
                if (!TryMapCategory(Path.GetFileNameWithoutExtension(normPath), out LocCategory cat))
                {
                    continue;
                }
                try
                {
                    byte[] bytes = File.ReadAllBytes(jsonPath);
                    IngestJsonBytes(cat, bytes);
                }
                catch
                {
                    // Skip broken JSON
                }
            }
        }
        catch
        {
            // Ignore unreadable folders
        }
    }

    private void LoadPck(string pckPath)
    {
        try
        {
            using FileStream fs = new FileStream(pckPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using BinaryReader br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

            if (fs.Length < 24)
            {
                return;
            }
            byte[] magic = br.ReadBytes(4);
            if (magic.Length != 4 || magic[0] != (byte)'G' || magic[1] != (byte)'D' || magic[2] != (byte)'P' || magic[3] != (byte)'C')
            {
                return;
            }

            uint packVersion = br.ReadUInt32();
            br.ReadUInt32(); // major
            br.ReadUInt32(); // minor
            br.ReadUInt32(); // patch

            ulong fileBase = 0;
            if (packVersion >= 2)
            {
                uint flags = br.ReadUInt32();
                if ((flags & 1u) != 0)
                {
                    // Encrypted PCK directory; cannot inspect directly
                    return;
                }
                fileBase = br.ReadUInt64();
            }

            if (packVersion >= 3)
            {
                ulong dirOffset = br.ReadUInt64();
                if (dirOffset >= (ulong)fs.Length)
                {
                    return;
                }
                fs.Seek((long)dirOffset, SeekOrigin.Begin);
            }
            else
            {
                // 16 reserved uint32 values in v1/v2
                fs.Seek(16 * 4, SeekOrigin.Current);
            }

            if (fs.Position + 4 > fs.Length)
            {
                return;
            }
            uint fileCount = br.ReadUInt32();
            if (fileCount > 500_000)
            {
                return;
            }

            var targets = new List<(LocCategory Cat, long AbsOffset, int Size)>();
            for (uint i = 0; i < fileCount; i++)
            {
                if (fs.Position + 4 > fs.Length)
                {
                    break;
                }
                uint pathLen = br.ReadUInt32();
                if (pathLen > 4096 || fs.Position + pathLen + 32 > fs.Length)
                {
                    break;
                }
                byte[] pathBytes = br.ReadBytes((int)pathLen);
                ulong offset = br.ReadUInt64();
                ulong size = br.ReadUInt64();
                fs.Seek(16, SeekOrigin.Current); // md5
                if (packVersion >= 2)
                {
                    if (fs.Position + 4 > fs.Length)
                    {
                        break;
                    }
                    br.ReadUInt32(); // entry flags
                }

                string path = Encoding.UTF8.GetString(pathBytes).TrimEnd('\0').Replace('\\', '/');
                string lower = path.ToLowerInvariant();
                if ((!lower.Contains($"/{_locale}/", StringComparison.Ordinal) && !lower.StartsWith($"{_locale}/", StringComparison.Ordinal))
                    || !lower.EndsWith(".json", StringComparison.Ordinal))
                {
                    continue;
                }
                string fileName = Path.GetFileNameWithoutExtension(lower);
                if (!TryMapCategory(fileName, out LocCategory cat))
                {
                    continue;
                }
                if (size == 0 || size > 8_000_000)
                {
                    continue;
                }
                ulong absU = fileBase + offset;
                if (absU > (ulong)fs.Length || absU + size > (ulong)fs.Length)
                {
                    continue;
                }
                targets.Add((cat, (long)absU, (int)size));
            }

            bool isModPck = !pckPath.EndsWith("SlayTheSpire2.pck", StringComparison.OrdinalIgnoreCase);
            HashSet<string>? pckChars = isModPck ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
            HashSet<string>? pckCards = isModPck ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;

            foreach ((LocCategory cat, long absOffset, int size) in targets)
            {
                fs.Seek(absOffset, SeekOrigin.Begin);
                byte[] buf = br.ReadBytes(size);
                HashSet<string>? sink = cat == LocCategory.Character ? pckChars : (cat == LocCategory.Card ? pckCards : null);
                IngestJsonBytes(cat, buf, sink);
            }

            if (pckChars != null && pckCards != null && pckChars.Count == 1 && pckCards.Count > 0)
            {
                string ownerChar = AnalyticsAggregator.NormalizeCharacterId(pckChars.First());
                if (!string.IsNullOrEmpty(ownerChar))
                {
                    foreach (string cardId in pckCards)
                    {
                        ModPckCardOwners.TryAdd(cardId, ownerChar);
                    }
                }
            }
        }
        catch
        {
            // Skip unreadable or non-standard mod PCKs cleanly
        }
    }

    private void IngestJsonBytes(LocCategory category, byte[] bytes, HashSet<string>? collectedIds = null)
    {
        if (bytes.Length == 0)
        {
            return;
        }
        // Strip UTF-8 BOM if present
        int start = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) ? 3 : 0;
        ReadOnlyMemory<byte> span = bytes.AsMemory(start);
        try
        {
            using JsonDocument doc = JsonDocument.Parse(span);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return;
            }
            CategoryStore store = _stores[(int)category];
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String)
                {
                    continue;
                }
                string key = prop.Name;
                bool isTitle = key.EndsWith(".title", StringComparison.OrdinalIgnoreCase);
                bool isName = !isTitle && key.EndsWith(".name", StringComparison.OrdinalIgnoreCase);
                if (!isTitle && !isName)
                {
                    continue;
                }
                string? rawVal = prop.Value.GetString();
                if (string.IsNullOrWhiteSpace(rawVal))
                {
                    continue;
                }
                string cleaned = StripTags(rawVal);
                if (string.IsNullOrEmpty(cleaned))
                {
                    continue;
                }
                int suffixLen = isTitle ? 6 : 5;
                string id = key.Substring(0, key.Length - suffixLen).Trim().ToUpperInvariant();
                if (string.IsNullOrEmpty(id))
                {
                    continue;
                }
                if (isTitle)
                {
                    store.Exact[id] = cleaned;
                    collectedIds?.Add(id);
                }
                else
                {
                    store.Exact.TryAdd(id, cleaned);
                }
                RegisterAliases(store.Alias, id, cleaned);
            }
            LoadedFileCount++;
        }
        catch
        {
            // Ignore malformed JSON entries
        }
    }

    private static void RegisterAliases(ConcurrentDictionary<string, string> alias, string id, string val)
    {
        int dash = id.IndexOf('-');
        if (dash >= 0 && dash + 1 < id.Length)
        {
            alias.TryAdd(id.Substring(dash + 1), val);
        }

        foreach (string token in CompoundTokens)
        {
            int idx = id.IndexOf(token, StringComparison.Ordinal);
            if (idx >= 0 && idx + token.Length < id.Length)
            {
                alias.TryAdd(id.Substring(idx + token.Length), val);
            }
        }

        int us = id.IndexOf('_');
        if (us >= 3 && us + 4 <= id.Length)
        {
            alias.TryAdd(id.Substring(us + 1), val);
        }
    }

    private static string StripPrefix(string id)
    {
        int dash = id.IndexOf('-');
        if (dash >= 0 && dash + 1 < id.Length)
        {
            return id.Substring(dash + 1);
        }
        foreach (string token in CompoundTokens)
        {
            int idx = id.IndexOf(token, StringComparison.Ordinal);
            if (idx >= 0 && idx + token.Length < id.Length)
            {
                return id.Substring(idx + token.Length);
            }
        }
        return "";
    }

    private static bool TryMapCategory(string fileNameWithoutExt, out LocCategory cat)
    {
        switch (fileNameWithoutExt)
        {
            case "cards":
                cat = LocCategory.Card;
                return true;
            case "characters":
                cat = LocCategory.Character;
                return true;
            case "relics":
                cat = LocCategory.Relic;
                return true;
            case "monsters":
                cat = LocCategory.Monster;
                return true;
            case "encounters":
                cat = LocCategory.Encounter;
                return true;
            case "potions":
                cat = LocCategory.Potion;
                return true;
            case "events":
                cat = LocCategory.Event;
                return true;
            case "ancients":
                cat = LocCategory.Ancient;
                return true;
            default:
                cat = default;
                return false;
        }
    }

    public static string StripTags(string t)
    {
        if (string.IsNullOrEmpty(t))
        {
            return "";
        }
        StringBuilder sb = new StringBuilder(t.Length);
        int depth = 0;
        foreach (char ch in t)
        {
            if (ch == '[') { depth++; continue; }
            if (ch == ']' && depth > 0) { depth--; continue; }
            if (depth == 0) sb.Append(ch);
        }
        return sb.ToString().Trim();
    }
}
