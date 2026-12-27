using System;
using System.Collections.Concurrent;
using System.IO;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;
using MegaCrit.Sts2.Core.Models;
using SpireAdvisor;
using SpireAdvisor.Decisions;
using SpireStyleRecorder.Stats;

namespace SpireStyleRecorder.Ui;

internal static class NameResolver
{
    private static readonly ConcurrentDictionary<string, string> _cards = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> _relics = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> _chars = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> _monsters = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> _potions = new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, CardModel> _cardModels = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, CharacterModel> _charModels = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, RelicModel> _relicModels = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Generic.Dictionary<string, Texture2D?> _cardPortraitCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Generic.Dictionary<string, Texture2D?> _cardBigPortraitCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Generic.Dictionary<string, Texture2D?> _charIconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Generic.Dictionary<string, Texture2D?> _relicIconCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly object _zhLock = new();
    private static readonly object _enLock = new();
    private static readonly object _poolLock = new();
    private static readonly object _assetLock = new();
    private static volatile ZhLocalizationIndex? _diskIndexZh;
    private static volatile ZhLocalizationIndex? _diskIndexEn;
    private static volatile ModAssetIndex? _modAssets;
    private static volatile bool _poolsLoaded;
    private static volatile bool _gameIsChinese = true;
    private static readonly CardPoolIndex _cardPools = new();

    public static Font? BodyFont { get; private set; }
    public static Font? BoldFont { get; private set; }

    public static void Init()
    {
        LoadFonts();
        _gameIsChinese = (LocManager.Instance?.Language ?? "").StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        _cards.Clear();
        _relics.Clear();
        _chars.Clear();
        _monsters.Clear();
        _potions.Clear();
        _cardModels.Clear();
        _charModels.Clear();
        _relicModels.Clear();
        _cardPortraitCache.Clear();
        _cardBigPortraitCache.Clear();
        _charIconCache.Clear();
        _relicIconCache.Clear();
        _cardPools.ClearLive();

        try
        {
            foreach (AbstractModel m in ModelDb.All)
            {
                ModelId? mid = m?.Id;
                if (mid == null || string.IsNullOrEmpty(mid.Entry))
                {
                    continue;
                }
                string id = mid.Entry;
                switch (m)
                {
                    case CardModel cm:
                        if (!string.IsNullOrEmpty(cm.Title))
                        {
                            _cards[id] = ZhLocalizationIndex.StripTags(cm.Title);
                        }
                        _cardModels[id] = cm;
                        RegisterCardPoolFallback(id, cm);
                        break;
                    case RelicModel rm:
                        TrySet(_relics, id, rm.Title);
                        _relicModels[id] = rm;
                        break;
                    case CharacterModel chm:
                        string normChar = AnalyticsAggregator.NormalizeCharacterId(id);
                        TrySet(_chars, normChar, chm.Title);
                        _charModels[normChar] = chm;
                        break;
                    case MonsterModel mm:
                        TrySet(_monsters, id, mm.Title);
                        break;
                    case PotionModel pm:
                        TrySet(_potions, id, pm.Title);
                        break;
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn("NameResolver.Init partial skip: " + e.Message);
        }

        try
        {
            foreach (CharacterModel chm in ModelDb.AllCharacters)
            {
                if (chm == null)
                {
                    continue;
                }
                string id = chm.Id?.Entry ?? "";
                if (!string.IsNullOrEmpty(id) && !CardPoolIndex.IsPseudoCharacter(id))
                {
                    RegisterCharacterCardPool(chm, id);
                }
            }
            Log.Info($"NameResolver live card pools ready: {_cardPools.LiveEntryCount} entries");
        }
        catch (Exception e)
        {
            Log.Warn("NameResolver live card pools partial skip: " + e.Message);
        }

        // Pre-warm current locale .pck / Workshop index first, then the alternate locale, then mod asset index
        bool primaryZh = Labels.Chinese;
        Task.Run(() =>
        {
            EnsureLocaleLoaded(primaryZh);
            EnsureLocaleLoaded(!primaryZh);
            EnsureModAssetsLoaded();
        });
    }

    private static void EnsureModAssetsLoaded()
    {
        if (_modAssets != null)
        {
            return;
        }
        lock (_assetLock)
        {
            if (_modAssets != null)
            {
                return;
            }
            string gameDir = ResolveGameDir();
            ModAssetIndex idx = ModAssetIndex.LoadFromGameDir(gameDir);
            _modAssets = idx;
            Log.Info($"ModAssetIndex ready: {idx.PckCount} .pck packs, {idx.CardCount} card portraits, {idx.CharCount} character icons indexed");
        }
    }

    private static void RegisterCharacterCardPool(CharacterModel chm, string charEntryId)
    {
        try
        {
            CardPoolModel? pool = chm.CardPool;
            if (pool == null || pool.IsColorless)
            {
                return;
            }
            var ids = pool.AllCardIds;
            if (ids == null)
            {
                return;
            }
            foreach (ModelId cid in ids)
            {
                if (!string.IsNullOrEmpty(cid.Entry))
                {
                    _cardPools.SetLive(cid.Entry, charEntryId, "CHARACTER", overwrite: true);
                }
            }
        }
        catch { }
    }

    private static void RegisterCardPoolFallback(string cardEntryId, CardModel cm)
    {
        try
        {
            CardPoolModel? pool = cm.Pool;
            if (pool == null)
            {
                return;
            }
            string poolEntry = (pool.Id?.Entry ?? "").ToUpperInvariant();
            string kind = pool.IsColorless || poolEntry.Contains("COLORLESS") ? "COLORLESS"
                : poolEntry.Contains("CURSE") ? "CURSE"
                : poolEntry.Contains("EVENT") ? "EVENT"
                : poolEntry.Contains("STATUS") ? "STATUS"
                : poolEntry.Contains("TOKEN") ? "TOKEN"
                : poolEntry.Contains("QUEST") ? "QUEST"
                : "";
            if (!string.IsNullOrEmpty(kind))
            {
                _cardPools.SetLive(cardEntryId, "", kind, overwrite: false);
            }
        }
        catch { }
    }

    public static void EnsureDiskIndexLoaded() => EnsureLocaleLoaded(Labels.Chinese);

    public static void EnsureCurrentLocaleAsync()
    {
        bool needZh = Labels.Chinese;
        if ((needZh && _diskIndexZh != null) || (!needZh && _diskIndexEn != null))
        {
            return;
        }
        Task.Run(() => EnsureLocaleLoaded(needZh));
    }

    private static void EnsureLocaleLoaded(bool chinese)
    {
        if (chinese && _diskIndexZh != null) return;
        if (!chinese && _diskIndexEn != null) return;

        object gate = chinese ? _zhLock : _enLock;
        lock (gate)
        {
            if (chinese && _diskIndexZh != null) return;
            if (!chinese && _diskIndexEn != null) return;

            string locale = chinese ? "zhs" : "eng";
            string gameDir = ResolveGameDir();
            ZhLocalizationIndex idx = ZhLocalizationIndex.LoadFromGameDir(gameDir, locale);
            if (!_poolsLoaded)
            {
                lock (_poolLock)
                {
                    if (!_poolsLoaded)
                    {
                        string vocabDir = !string.IsNullOrWhiteSpace(Entry.ModDir)
                            ? Path.Combine(Entry.ModDir, "vocab")
                            : Path.Combine(Path.GetDirectoryName(typeof(NameResolver).Assembly.Location) ?? "", "vocab");
                        _cardPools.LoadFromVocabAndLoc(vocabDir, idx);
                        _poolsLoaded = true;
                    }
                }
            }
            if (chinese)
            {
                _diskIndexZh = idx;
            }
            else
            {
                _diskIndexEn = idx;
            }
            Log.Info($"NameResolver disk {locale} index ready: {idx.LoadedFileCount} files, {idx.TotalEntryCount} keys, {_cardPools.DiskEntryCount} card pools (from {gameDir})");
        }
    }

    private static ZhLocalizationIndex? CurrentDiskIndex => Labels.Chinese ? _diskIndexZh : _diskIndexEn;

    private static string ResolveGameDir()
    {
        try
        {
            string exeDir = Path.GetDirectoryName(OS.GetExecutablePath()) ?? "";
            if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir))
            {
                return exeDir;
            }
        }
        catch { }

        try
        {
            string asmDir = Path.GetDirectoryName(typeof(NameResolver).Assembly.Location) ?? "";
            if (!string.IsNullOrEmpty(asmDir))
            {
                // mods\SpireStyleRecorder -> game root
                string root = Path.GetFullPath(Path.Combine(asmDir, "..", ".."));
                if (Directory.Exists(root))
                {
                    return root;
                }
            }
        }
        catch { }

        return "";
    }

    private static void LoadFonts()
    {
        try
        {
            BodyFont = ResourceLoader.Load<Font>("res://themes/fonts/zhs/source_han_serif_sc_medium_shared.tres")
                ?? FontManager.GetSubstituteFont("zhs", FontType.Regular);
            BoldFont = FontManager.GetSubstituteFont("zhs", FontType.Bold) ?? BodyFont;
        }
        catch (Exception e)
        {
            Log.Warn("NameResolver font load failed: " + e.Message);
        }
    }

    private static void TrySet(ConcurrentDictionary<string, string> map, string key, LocString? ls)
    {
        if (ls == null || ls.IsEmpty)
        {
            return;
        }
        try
        {
            string txt = ZhLocalizationIndex.StripTags(ls.GetFormattedText());
            if (!string.IsNullOrEmpty(txt))
            {
                map[key] = txt;
            }
        }
        catch { }
    }

    public static string CardName(string id)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(id);
        if (string.IsNullOrEmpty(norm))
        {
            return "";
        }
        if (norm.Equals("PET", StringComparison.OrdinalIgnoreCase))
        {
            return Labels.Chinese ? "召唤物/宠物" : "Summon / Pet";
        }
        if (norm.Equals("RELIC_OR_POWER", StringComparison.OrdinalIgnoreCase))
        {
            return Labels.Chinese ? "遗物/能力伤害" : "Relic / Power Damage";
        }
        ZhLocalizationIndex? idx = CurrentDiskIndex;
        if (Labels.Chinese == _gameIsChinese)
        {
            if (_cards.TryGetValue(norm, out string? live))
            {
                return live;
            }
            return idx != null ? idx.ResolveCard(norm) : norm;
        }
        if (idx != null)
        {
            string loc = idx.ResolveCard(norm);
            if (!string.IsNullOrEmpty(loc) && !string.Equals(loc, norm, StringComparison.OrdinalIgnoreCase))
            {
                return loc;
            }
        }
        return _cards.TryGetValue(norm, out string? fallbackLive) ? fallbackLive : norm;
    }

    public static string RelicName(string id)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(id);
        if (string.IsNullOrEmpty(norm))
        {
            return "";
        }
        ZhLocalizationIndex? idx = CurrentDiskIndex;
        if (Labels.Chinese == _gameIsChinese)
        {
            if (_relics.TryGetValue(norm, out string? live))
            {
                return live;
            }
            return idx != null ? idx.ResolveRelic(norm) : norm;
        }
        if (idx != null)
        {
            string loc = idx.ResolveRelic(norm);
            if (!string.IsNullOrEmpty(loc) && !string.Equals(loc, norm, StringComparison.OrdinalIgnoreCase))
            {
                return loc;
            }
        }
        return _relics.TryGetValue(norm, out string? fallbackLive) ? fallbackLive : norm;
    }

    public static string CharName(string id)
    {
        string norm = AnalyticsAggregator.NormalizeCharacterId(id);
        ZhLocalizationIndex? idx = CurrentDiskIndex;
        if (Labels.Chinese == _gameIsChinese)
        {
            if (_chars.TryGetValue(norm, out string? live))
            {
                return live;
            }
            if (idx != null)
            {
                return idx.ResolveCharacter(norm);
            }
        }
        else
        {
            if (idx != null)
            {
                string loc = idx.ResolveCharacter(norm);
                if (!string.IsNullOrEmpty(loc) && !string.Equals(loc, norm, StringComparison.OrdinalIgnoreCase))
                {
                    return loc;
                }
            }
            if (_chars.TryGetValue(norm, out string? fallbackLive))
            {
                return fallbackLive;
            }
        }
        string builtin = Labels.CharacterName(norm);
        return !string.IsNullOrEmpty(builtin) && !string.Equals(builtin, norm, StringComparison.OrdinalIgnoreCase)
            ? builtin
            : norm;
    }

    public static string MonsterName(string id)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(id);
        if (string.IsNullOrEmpty(norm))
        {
            return "";
        }
        ZhLocalizationIndex? idx = CurrentDiskIndex;
        if (Labels.Chinese == _gameIsChinese)
        {
            if (_monsters.TryGetValue(norm, out string? live))
            {
                return live;
            }
            return idx != null ? idx.ResolveMonster(norm) : norm;
        }
        if (idx != null)
        {
            string loc = idx.ResolveMonster(norm);
            if (!string.IsNullOrEmpty(loc) && !string.Equals(loc, norm, StringComparison.OrdinalIgnoreCase))
            {
                return loc;
            }
        }
        return _monsters.TryGetValue(norm, out string? fallbackLive) ? fallbackLive : norm;
    }

    public static string EncounterOrMonsterName(string id)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(id);
        if (string.IsNullOrEmpty(norm) || string.Equals(norm, "NONE", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }
        ZhLocalizationIndex? idx = CurrentDiskIndex;
        if (idx != null)
        {
            string resolved = idx.ResolveEncounterOrMonster(norm);
            if (!string.IsNullOrEmpty(resolved) && !string.Equals(resolved, norm, StringComparison.OrdinalIgnoreCase))
            {
                return resolved;
            }
        }
        if (_monsters.TryGetValue(norm, out string? live))
        {
            return live;
        }
        return idx != null ? idx.ResolveEncounterOrMonster(norm) : norm;
    }

    public static string ShopKindName(string kind)
    {
        return (kind ?? "").Trim().ToLowerInvariant() switch
        {
            "card" => Labels.Chinese ? "卡牌" : "Card",
            "relic" => Labels.Chinese ? "遗物" : "Relic",
            "potion" => Labels.Chinese ? "药水" : "Potion",
            "removal" => Labels.Chinese ? "删牌" : "Removal",
            _ => Labels.Chinese ? "其他" : "Other",
        };
    }

    public static string GameModeName(string mode)
    {
        return (mode ?? "").Trim().ToLowerInvariant() switch
        {
            "standard" => Labels.Chinese ? "标准" : "Standard",
            "dread" => Labels.Chinese ? "恐惧" : "Dread",
            "daily" => Labels.Chinese ? "每日" : "Daily",
            "blitz" => Labels.Chinese ? "闪电" : "Blitz",
            _ => Labels.Chinese ? "标准" : "Standard",
        };
    }

    public static bool IsCardOwnedByCharacter(string cardId, string characterId)
    {
        return _cardPools.IsOwnedByCharacter(cardId, characterId);
    }

    public static bool IsAnyCharacterCard(string cardId)
    {
        return _cardPools.IsAnyCharacterCard(cardId);
    }

    public static (string Label, string OwnerCharId, string PoolKind) GetCardOrigin(string cardId)
    {
        if (_cardPools.TryGetOwner(cardId, out CardOwnerInfo? info) && info != null)
        {
            if (string.Equals(info.PoolKind, "CHARACTER", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(info.CharacterId))
            {
                return (CharName(info.CharacterId), info.CharacterId, "CHARACTER");
            }
            return (CardPoolIndex.GetPoolLabel(info.PoolKind, Labels.Chinese), "", info.PoolKind);
        }
        return (Labels.Chinese ? "其他" : "Other", "", "OTHER");
    }

    public static string RoomName(string raw)
    {
        return (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "monster" => Labels.Chinese ? "普通怪" : "Monster",
            "elite" => Labels.Chinese ? "精英" : "Elite",
            "boss" => Labels.Chinese ? "首领" : "Boss",
            "shop" => Labels.Chinese ? "商店" : "Shop",
            "restsite" or "rest_site" => Labels.Chinese ? "火堆" : "Rest Site",
            "treasure" => Labels.Chinese ? "宝箱" : "Treasure",
            "unknown" => Labels.Chinese ? "未知事件" : "Event",
            "ancient" => Labels.Chinese ? "古神" : "Ancient",
            "" => Labels.Chinese ? "未知房间" : "Unknown",
            _ => raw ?? (Labels.Chinese ? "未知房间" : "Unknown"),
        };
    }

    public static Texture2D? GetCardPortrait(string? rawId, bool hd = false)
    {
        string id = AnalyticsAggregator.NormalizeModelId(rawId);
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        var cache = hd ? _cardBigPortraitCache : _cardPortraitCache;
        if (cache.TryGetValue(id, out Texture2D? cached))
        {
            return cached;
        }
        Texture2D? tex = null;
        try
        {
            if (_cardModels.TryGetValue(id, out CardModel? cm) && cm != null)
            {
                if (cm.HasPortrait)
                {
                    tex = hd ? (cm.BigPortrait ?? cm.Portrait) : (cm.Portrait ?? cm.BigPortrait);
                }
                if (tex == null && cm.HasBetaPortrait)
                {
                    string? bp = cm.BetaPortraitPath;
                    if (!string.IsNullOrEmpty(bp) && ResourceLoader.Exists(bp))
                    {
                        tex = ResourceLoader.Load<Texture2D>(bp);
                    }
                    tex ??= cm.Portrait ?? cm.BigPortrait;
                }
                if (tex == null)
                {
                    string? pp = cm.PortraitPath;
                    string? mp = CardModel.MissingPortraitPath;
                    if (!string.IsNullOrEmpty(pp) && !string.Equals(pp, mp, StringComparison.OrdinalIgnoreCase) && ResourceLoader.Exists(pp))
                    {
                        tex = ResourceLoader.Load<Texture2D>(pp);
                    }
                    if (tex == null && !string.IsNullOrEmpty(cm.BetaPortraitPath) && ResourceLoader.Exists(cm.BetaPortraitPath))
                    {
                        tex = ResourceLoader.Load<Texture2D>(cm.BetaPortraitPath);
                    }
                }
            }
        }
        catch { tex = null; }
        cache[id] = tex;
        if (tex != null)
        {
            return tex;
        }

        ModAssetIndex? ma = _modAssets;
        if (ma == null)
        {
            // Background scan not finished yet; remove null cache so next render retries.
            cache.Remove(id);
            return null;
        }
        try
        {
            tex = ma.GetCardPortrait(id);
        }
        catch { tex = null; }
        cache[id] = tex;
        return tex;
    }

    public static Texture2D? GetCharacterIcon(string? rawId)
    {
        string id = AnalyticsAggregator.NormalizeCharacterId(rawId);
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        if (_charIconCache.TryGetValue(id, out Texture2D? cached))
        {
            return cached;
        }
        Texture2D? tex = null;
        try
        {
            if (_charModels.TryGetValue(id, out CharacterModel? chm) && chm != null)
            {
                tex = chm.IconTexture ?? chm.CharacterSelectIcon;
                if (tex == null && !string.IsNullOrEmpty(chm.IconTexturePath) && ResourceLoader.Exists(chm.IconTexturePath))
                {
                    tex = ResourceLoader.Load<Texture2D>(chm.IconTexturePath);
                }
                if (tex == null && !string.IsNullOrEmpty(chm.CharacterSelectIconPath) && ResourceLoader.Exists(chm.CharacterSelectIconPath))
                {
                    tex = ResourceLoader.Load<Texture2D>(chm.CharacterSelectIconPath);
                }
            }
        }
        catch { tex = null; }
        if (tex != null)
        {
            _charIconCache[id] = tex;
            return tex;
        }

        ModAssetIndex? ma = _modAssets;
        if (ma == null)
        {
            return null;
        }
        try
        {
            tex = ma.GetCharacterIcon(id);
        }
        catch { tex = null; }
        _charIconCache[id] = tex;
        return tex;
    }

    public static Texture2D? GetRelicIcon(string? rawId)
    {
        string id = AnalyticsAggregator.NormalizeModelId(rawId);
        if (string.IsNullOrEmpty(id))
        {
            return null;
        }
        if (_relicIconCache.TryGetValue(id, out Texture2D? cached))
        {
            return cached;
        }
        Texture2D? tex = null;
        try
        {
            if (_relicModels.TryGetValue(id, out RelicModel? rm) && rm != null)
            {
                tex = rm.Icon;
            }
        }
        catch { tex = null; }
        _relicIconCache[id] = tex;
        return tex;
    }
}
