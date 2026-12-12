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

    private static readonly object _diskLock = new();
    private static volatile ZhLocalizationIndex? _diskIndex;
    private static readonly CardPoolIndex _cardPools = new();

    public static Font? BodyFont { get; private set; }
    public static Font? BoldFont { get; private set; }

    public static void Init()
    {
        LoadFonts();
        _cards.Clear();
        _relics.Clear();
        _chars.Clear();
        _monsters.Clear();
        _potions.Clear();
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
                        RegisterCardPoolFallback(id, cm);
                        break;
                    case RelicModel rm:
                        TrySet(_relics, id, rm.Title);
                        break;
                    case CharacterModel chm:
                        TrySet(_chars, AnalyticsAggregator.NormalizeCharacterId(id), chm.Title);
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

        // Pre-warm disk .pck / Workshop zhs index asynchronously
        Task.Run(EnsureDiskIndexLoaded);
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

    public static void EnsureDiskIndexLoaded()
    {
        if (_diskIndex != null)
        {
            return;
        }
        lock (_diskLock)
        {
            if (_diskIndex != null)
            {
                return;
            }
            string gameDir = ResolveGameDir();
            ZhLocalizationIndex idx = ZhLocalizationIndex.LoadFromGameDir(gameDir);
            string vocabDir = !string.IsNullOrWhiteSpace(Entry.ModDir)
                ? Path.Combine(Entry.ModDir, "vocab")
                : Path.Combine(Path.GetDirectoryName(typeof(NameResolver).Assembly.Location) ?? "", "vocab");
            _cardPools.LoadFromVocabAndLoc(vocabDir, idx);
            _diskIndex = idx;
            Log.Info($"NameResolver disk zhs index ready: {idx.LoadedFileCount} files, {idx.TotalEntryCount} keys, {_cardPools.DiskEntryCount} card pools (from {gameDir})");
        }
    }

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
        if (_cards.TryGetValue(norm, out string? live))
        {
            return live;
        }
        ZhLocalizationIndex? idx = _diskIndex;
        if (idx != null)
        {
            return idx.ResolveCard(norm);
        }
        if (norm.Equals("PET", StringComparison.OrdinalIgnoreCase)) return "召唤物/宠物";
        if (norm.Equals("RELIC_OR_POWER", StringComparison.OrdinalIgnoreCase)) return "遗物/能力伤害";
        return norm;
    }

    public static string RelicName(string id)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(id);
        if (string.IsNullOrEmpty(norm))
        {
            return "";
        }
        if (_relics.TryGetValue(norm, out string? live))
        {
            return live;
        }
        ZhLocalizationIndex? idx = _diskIndex;
        return idx != null ? idx.ResolveRelic(norm) : norm;
    }

    public static string CharName(string id)
    {
        string norm = AnalyticsAggregator.NormalizeCharacterId(id);
        if (_chars.TryGetValue(norm, out string? live))
        {
            return live;
        }
        ZhLocalizationIndex? idx = _diskIndex;
        if (idx != null)
        {
            return idx.ResolveCharacter(norm);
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
        if (_monsters.TryGetValue(norm, out string? live))
        {
            return live;
        }
        ZhLocalizationIndex? idx = _diskIndex;
        return idx != null ? idx.ResolveMonster(norm) : norm;
    }

    public static string EncounterOrMonsterName(string id)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(id);
        if (string.IsNullOrEmpty(norm) || string.Equals(norm, "NONE", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }
        ZhLocalizationIndex? idx = _diskIndex;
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
            "card" => "卡牌",
            "relic" => "遗物",
            "potion" => "药水",
            "removal" => "删牌",
            _ => "其他",
        };
    }

    public static string GameModeName(string mode)
    {
        return (mode ?? "").Trim().ToLowerInvariant() switch
        {
            "standard" => "标准",
            "dread" => "恐惧",
            "daily" => "每日",
            "blitz" => "闪电",
            _ => "标准",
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
            return (CardPoolIndex.GetPoolLabelZh(info.PoolKind), "", info.PoolKind);
        }
        return ("其他", "", "OTHER");
    }

    public static string RoomName(string raw)
    {
        return (raw ?? "").Trim().ToLowerInvariant() switch
        {
            "monster" => "普通怪",
            "elite" => "精英",
            "boss" => "首领",
            "shop" => "商店",
            "restsite" or "rest_site" => "火堆",
            "treasure" => "宝箱",
            "unknown" => "未知事件",
            "ancient" => "古神",
            "" => "未知房间",
            _ => raw ?? "未知房间",
        };
    }
}
