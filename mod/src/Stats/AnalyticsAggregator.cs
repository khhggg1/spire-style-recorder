using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace SpireStyleRecorder.Stats;

public sealed class VanillaVocabSets
{
    public HashSet<string> Characters { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Cards { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Relics { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsLoaded => Characters.Count > 0 && Cards.Count > 0;

    public static VanillaVocabSets Load(string vocabJsonPath)
    {
        VanillaVocabSets sets = new VanillaVocabSets();
        if (string.IsNullOrWhiteSpace(vocabJsonPath) || !File.Exists(vocabJsonPath))
        {
            return sets;
        }
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(vocabJsonPath));
            if (doc.RootElement.TryGetProperty("categories", out JsonElement cats) && cats.ValueKind == JsonValueKind.Object)
            {
                LoadCategory(cats, "character", sets.Characters);
                LoadCategory(cats, "card", sets.Cards);
                LoadCategory(cats, "relic", sets.Relics);
            }
        }
        catch
        {
            // Return partial/empty sets cleanly; never crash aggregation.
        }
        return sets;
    }

    private static void LoadCategory(JsonElement cats, string name, HashSet<string> target)
    {
        if (!cats.TryGetProperty(name, out JsonElement catObj))
        {
            return;
        }
        JsonElement arr = catObj;
        if (catObj.ValueKind == JsonValueKind.Object && catObj.TryGetProperty("entries", out JsonElement ent))
        {
            arr = ent;
        }
        if (arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s) && !s.StartsWith("<", StringComparison.Ordinal))
                {
                    target.Add(s);
                }
            }
        }
    }

    public bool IsVanillaCharacter(string id) => !IsLoaded || string.IsNullOrEmpty(id) || Characters.Contains(id);

    public bool IsVanillaCard(string id) => !IsLoaded || string.IsNullOrEmpty(id) || Cards.Contains(id);

    public bool IsVanillaRelic(string id) => !IsLoaded || string.IsNullOrEmpty(id) || Relics.Contains(id);
}

public static class AnalyticsAggregator
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static string NormalizeModelId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }
        string s = raw.Trim();
        int dot = s.IndexOf('.');
        if (dot >= 0 && dot + 1 < s.Length)
        {
            s = s.Substring(dot + 1);
        }
        return s.Trim();
    }

    public static string NormalizeCharacterId(string? raw)
    {
        string s = NormalizeModelId(raw).ToUpperInvariant();
        return s switch
        {
            "THE_IRONCLAD" or "WARRIOR" => "IRONCLAD",
            "THE_SILENT" => "SILENT",
            "THE_DEFECT" or "ROBOT" => "DEFECT",
            "THE_FOOL" => "FOOL",
            "THE_REGENT" => "REGENT",
            "THE_NECROBINDER" or "NECRO" => "NECROBINDER",
            _ => s,
        };
    }

    public static List<WhoCarriedSummary> LoadAllRuns(
        string styleDataDir,
        string? sts2AppDataDir,
        string vocabJsonPath,
        ulong localSteamId,
        bool includeNativeHistory)
    {
        VanillaVocabSets vocab = VanillaVocabSets.Load(vocabJsonPath);
        List<WhoCarriedSummary> runs = new List<WhoCarriedSummary>();
        HashSet<string> recordedDedupKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Load recorded solo & multiplayer runs from SpireStyle
        foreach (string sub in new[] { "runs", "multiplayer_runs" })
        {
            string dir = Path.Combine(styleDataDir, sub);
            if (!Directory.Exists(dir))
            {
                continue;
            }
            foreach (string runDir in Directory.EnumerateDirectories(dir))
            {
                WhoCarriedSummary? summary = TryLoadRecordedRun(runDir, vocab);
                if (summary == null)
                {
                    continue;
                }
                runs.Add(summary);
                string key = DedupKey(summary.Seed, summary.StartTimeUnix);
                if (!string.IsNullOrEmpty(key))
                {
                    recordedDedupKeys.Add(key);
                }
            }
        }

        // 2. Load native STS2 .run history files
        if (includeNativeHistory && !string.IsNullOrWhiteSpace(sts2AppDataDir) && Directory.Exists(sts2AppDataDir))
        {
            string steamDir = Path.Combine(sts2AppDataDir, "steam");
            if (Directory.Exists(steamDir))
            {
                foreach (string runFile in Directory.EnumerateFiles(steamDir, "*.run", SearchOption.AllDirectories))
                {
                    if (!runFile.Replace('\\', '/').Contains("/saves/history/", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    WhoCarriedSummary? native = TryParseNativeRunFile(runFile, vocab, localSteamId);
                    if (native == null)
                    {
                        continue;
                    }
                    string key = DedupKey(native.Seed, native.StartTimeUnix);
                    if (!string.IsNullOrEmpty(key) && recordedDedupKeys.Contains(key))
                    {
                        continue;
                    }
                    if (!string.IsNullOrEmpty(key))
                    {
                        recordedDedupKeys.Add(key);
                    }
                    runs.Add(native);
                }
            }
        }

        runs.Sort((a, b) =>
        {
            int t = b.StartTimeUnix.CompareTo(a.StartTimeUnix);
            if (t != 0)
            {
                return t;
            }
            return string.Compare(b.StartedAt, a.StartedAt, StringComparison.Ordinal);
        });
        return runs;
    }

    private static string DedupKey(string seed, long startTimeUnix)
    {
        if (string.IsNullOrWhiteSpace(seed) || startTimeUnix <= 0)
        {
            return "";
        }
        // Bucket start_time to 120s window in case mod clock vs native save clock differs by a few seconds.
        return seed.Trim().ToUpperInvariant() + ":" + (startTimeUnix / 120);
    }

    private static WhoCarriedSummary? TryLoadRecordedRun(string runDir, VanillaVocabSets vocab)
    {
        try
        {
            string wcPath = Path.Combine(runDir, "who_carried.json");
            if (File.Exists(wcPath))
            {
                WhoCarriedSummary? wc = JsonSerializer.Deserialize<WhoCarriedSummary>(File.ReadAllText(wcPath), JsonOpts);
                if (wc != null)
                {
                    if (wc.StartTimeUnix <= 0 && DateTimeOffset.TryParse(wc.StartedAt, out var dto))
                    {
                        wc.StartTimeUnix = dto.ToUnixTimeSeconds();
                    }
                    wc.HasModdedContent = wc.HasModdedContent || DetectModded(wc, vocab);
                    if (wc.Awards.Count == 0 && wc.HasCombatStats)
                    {
                        wc.Awards = AwardsCalculator.ComputeAwards(wc.Players, wc.IsMultiplayer);
                    }
                    return wc;
                }
            }

            // Fallback for v1.0.0 recorded runs (meta.json + steps.jsonl)
            string metaPath = Path.Combine(runDir, "meta.json");
            if (!File.Exists(metaPath))
            {
                return null;
            }
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(metaPath));
            JsonElement root = doc.RootElement;
            WhoCarriedSummary summary = new WhoCarriedSummary
            {
                RunId = GetString(root, "run_id") ?? Path.GetFileName(runDir),
                SourceTag = "recorded",
                Seed = GetString(root, "seed") ?? "",
                StartedAt = GetString(root, "started_at") ?? "",
                DurationSec = GetDouble(root, "duration_sec"),
                GameVersion = GetString(root, "game_version") ?? "",
                Ascension = GetInt(root, "ascension"),
                GameMode = GetString(root, "game_mode") ?? "Standard",
                Outcome = GetString(root, "outcome") ?? "UNKNOWN",
                Floor = GetInt(root, "floor"),
                Act = Math.Max(1, GetInt(root, "act")),
                IsMultiplayer = false,
                HasCombatStats = false,
            };
            if (DateTimeOffset.TryParse(summary.StartedAt, out var dt))
            {
                summary.StartTimeUnix = dt.ToUnixTimeSeconds();
            }
            PlayerRunStats ps = new PlayerRunStats
            {
                Seat = 0,
                IsMe = true,
                Character = NormalizeCharacterId(GetString(root, "character")),
                PlayerName = "我",
                FinalHp = GetInt(root, "hp"),
                FinalMaxHp = GetInt(root, "max_hp"),
            };
            if (root.TryGetProperty("deck", out JsonElement deckEl) && deckEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement c in deckEl.EnumerateArray())
                {
                    ps.Deck.Add(new DeckCardEntry
                    {
                        Id = NormalizeModelId(GetString(c, "id")),
                        Upgraded = c.TryGetProperty("upgraded", out var u) && u.ValueKind == JsonValueKind.True,
                    });
                }
            }
            if (root.TryGetProperty("relics", out JsonElement relEl) && relEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement r in relEl.EnumerateArray())
                {
                    if (r.ValueKind == JsonValueKind.String)
                    {
                        ps.Relics.Add(NormalizeModelId(r.GetString()));
                    }
                }
            }
            summary.Players.Add(ps);
            PopulateFromStepsJsonl(Path.Combine(runDir, "steps.jsonl"), summary);
            summary.HasModdedContent = DetectModded(summary, vocab);
            return summary;
        }
        catch
        {
            return null;
        }
    }

    private static void PopulateFromStepsJsonl(string stepsPath, WhoCarriedSummary summary)
    {
        if (!File.Exists(stepsPath))
        {
            return;
        }
        try
        {
            foreach (string rawLine in File.ReadLines(stepsPath))
            {
                if (string.IsNullOrWhiteSpace(rawLine))
                {
                    continue;
                }
                using JsonDocument sdoc = JsonDocument.Parse(rawLine);
                JsonElement st = sdoc.RootElement;
                if (!st.TryGetProperty("matched", out var m) || m.ValueKind != JsonValueKind.True)
                {
                    continue;
                }
                string kind = GetString(st, "kind") ?? "";
                int chosenRow = GetInt(st, "chosen_row", -1);
                if (chosenRow < 0 || !st.TryGetProperty("candidates", out var cands) || cands.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }
                int floor = 0, hp = 0, maxHp = 0;
                if (st.TryGetProperty("context", out var ctx) && ctx.ValueKind == JsonValueKind.Object)
                {
                    floor = GetInt(ctx, "floor");
                    hp = GetInt(ctx, "hp");
                    maxHp = GetInt(ctx, "max_hp");
                }
                JsonElement? chosenCand = null;
                foreach (JsonElement cand in cands.EnumerateArray())
                {
                    if (GetInt(cand, "row", -1) == chosenRow)
                    {
                        chosenCand = cand;
                    }
                    if (kind == "CardReward" && GetString(cand, "verb") == "PickOfferCard")
                    {
                        string cid = NormalizeModelId(GetString(cand, "card_id"));
                        if (!string.IsNullOrEmpty(cid))
                        {
                            summary.LocalCardChoices.Add(new CardChoiceRecord
                            {
                                CardId = cid,
                                Upgraded = cand.TryGetProperty("card_upgraded", out var up) && up.ValueKind == JsonValueKind.True,
                                WasPicked = (GetInt(cand, "row", -1) == chosenRow),
                                Floor = floor,
                            });
                        }
                    }
                }
                if (chosenCand is not { } cc)
                {
                    continue;
                }
                if (kind == "Rest")
                {
                    string rid = GetString(cc, "rest_id") ?? "";
                    if (!string.IsNullOrEmpty(rid))
                    {
                        summary.LocalRestChoices.Add(new RestChoiceRecord { OptionId = rid, Floor = floor, Hp = hp, MaxHp = maxHp });
                    }
                }
                else if (kind == "Map" && cands.GetArrayLength() > 1)
                {
                    string mtype = GetString(cc, "map_type") ?? "";
                    if (!string.IsNullOrEmpty(mtype))
                    {
                        summary.LocalMapRooms[mtype] = summary.LocalMapRooms.TryGetValue(mtype, out int cnt) ? cnt + 1 : 1;
                    }
                }
                else if (kind == "Shop" && GetString(cc, "verb") == "ChooseOption")
                {
                    string skind = GetString(cc, "shop_kind") ?? "Other";
                    string item = GetString(cc, "card_id") ?? GetString(cc, "relic_id") ?? GetString(cc, "potion_id") ?? skind;
                    summary.LocalShopBuys.Add(new ShopBuyRecord { Kind = skind, ItemId = NormalizeModelId(item), Floor = floor });
                }
            }
        }
        catch { }
    }

    public static WhoCarriedSummary? TryParseNativeRunFile(string path, VanillaVocabSets vocab, ulong localSteamId)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(path));
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("players", out JsonElement playersEl) || playersEl.ValueKind != JsonValueKind.Array || playersEl.GetArrayLength() == 0)
            {
                return null;
            }

            bool win = root.TryGetProperty("win", out var w) && w.ValueKind == JsonValueKind.True;
            bool abandoned = root.TryGetProperty("was_abandoned", out var ab) && ab.ValueKind == JsonValueKind.True;
            long startUnix = GetLong(root, "start_time");
            if (startUnix <= 0 && long.TryParse(Path.GetFileNameWithoutExtension(path), out long fnameTs))
            {
                startUnix = fnameTs;
            }
            string startedIso = startUnix > 0
                ? DateTimeOffset.FromUnixTimeSeconds(startUnix).ToLocalTime().ToString("o")
                : File.GetLastWriteTime(path).ToString("o");

            string killedEnc = NormalizeModelId(GetString(root, "killed_by_encounter"));
            string killedEvt = NormalizeModelId(GetString(root, "killed_by_event"));
            string killedBy = (!string.IsNullOrEmpty(killedEnc) && killedEnc != "NONE") ? killedEnc
                : (!string.IsNullOrEmpty(killedEvt) && killedEvt != "NONE") ? killedEvt : "";

            bool isMp = playersEl.GetArrayLength() > 1;
            WhoCarriedSummary summary = new WhoCarriedSummary
            {
                RunId = "hist_" + Path.GetFileNameWithoutExtension(path),
                SourceTag = "native_history",
                Seed = GetString(root, "seed") ?? "",
                StartTimeUnix = startUnix,
                StartedAt = startedIso,
                DurationSec = GetDouble(root, "run_time"),
                GameVersion = GetString(root, "build_id") ?? "",
                Ascension = GetInt(root, "ascension"),
                GameMode = CapitalizeMode(GetString(root, "game_mode") ?? "standard"),
                Outcome = win ? "VICTORY" : (abandoned ? "ABANDONED" : "DEFEAT"),
                KilledBy = killedBy,
                IsMultiplayer = isMp,
                HasCombatStats = false,
            };

            Dictionary<ulong, PlayerRunStats> playerById = new Dictionary<ulong, PlayerRunStats>();
            int seat = 0;
            foreach (JsonElement pEl in playersEl.EnumerateArray())
            {
                ulong pid = GetULong(pEl, "id");
                string ch = NormalizeCharacterId(GetString(pEl, "character"));
                bool isMe = (!isMp && seat == 0) || (localSteamId != 0 && pid == localSteamId) || (!isMp && pid == 1);
                PlayerRunStats ps = new PlayerRunStats
                {
                    Seat = seat,
                    PlayerId = pid,
                    IsMe = isMe,
                    Character = ch,
                    PlayerName = isMe ? "我" : (pid > 1000 ? $"队友 ({pid % 10000:D4})" : $"队友 #{seat + 1}"),
                };
                if (pEl.TryGetProperty("deck", out var deckEl) && deckEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement cEl in deckEl.EnumerateArray())
                    {
                        ps.Deck.Add(new DeckCardEntry
                        {
                            Id = NormalizeModelId(GetString(cEl, "id")),
                            Upgraded = GetInt(cEl, "current_upgrade_level") > 0,
                        });
                    }
                }
                if (pEl.TryGetProperty("relics", out var relEl) && relEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement rEl in relEl.EnumerateArray())
                    {
                        string rid = rEl.ValueKind == JsonValueKind.String
                            ? NormalizeModelId(rEl.GetString())
                            : NormalizeModelId(GetString(rEl, "id"));
                        if (!string.IsNullOrEmpty(rid))
                        {
                            ps.Relics.Add(rid);
                        }
                    }
                }
                if (pEl.TryGetProperty("potions", out var potEl) && potEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement poEl in potEl.EnumerateArray())
                    {
                        string poid = poEl.ValueKind == JsonValueKind.String
                            ? NormalizeModelId(poEl.GetString())
                            : NormalizeModelId(GetString(poEl, "id"));
                        if (!string.IsNullOrEmpty(poid))
                        {
                            ps.Potions.Add(poid);
                        }
                    }
                }
                summary.Players.Add(ps);
                if (pid != 0 && !playerById.ContainsKey(pid))
                {
                    playerById[pid] = ps;
                }
                seat++;
            }

            if (!summary.Players.Any(p => p.IsMe) && summary.Players.Count > 0)
            {
                summary.Players[0].IsMe = true;
                summary.Players[0].PlayerName = "我";
            }

            int floor = 0;
            int actsVisited = 0;
            if (root.TryGetProperty("map_point_history", out JsonElement mphEl) && mphEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement actArr in mphEl.EnumerateArray())
                {
                    if (actArr.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }
                    actsVisited++;
                    foreach (JsonElement nodeEl in actArr.EnumerateArray())
                    {
                        floor++;
                        string mpt = GetString(nodeEl, "map_point_type") ?? "";
                        if (!string.IsNullOrEmpty(mpt) && !string.Equals(mpt, "ancient", StringComparison.OrdinalIgnoreCase))
                        {
                            string normRoom = NormalizeRoomName(mpt);
                            summary.LocalMapRooms[normRoom] = summary.LocalMapRooms.TryGetValue(normRoom, out int rc) ? rc + 1 : 1;
                        }
                        if (!nodeEl.TryGetProperty("player_stats", out var statsArr) || statsArr.ValueKind != JsonValueKind.Array)
                        {
                            continue;
                        }
                        int idx = 0;
                        foreach (JsonElement pStat in statsArr.EnumerateArray())
                        {
                            ulong statPid = GetULong(pStat, "player_id");
                            PlayerRunStats? target = (statPid != 0 && playerById.TryGetValue(statPid, out var found))
                                ? found
                                : (idx < summary.Players.Count ? summary.Players[idx] : null);
                            idx++;
                            if (target == null)
                            {
                                continue;
                            }
                            target.GoldGained += GetInt(pStat, "gold_gained");
                            target.GoldSpent += GetInt(pStat, "gold_spent");
                            target.DamageTaken += GetInt(pStat, "damage_taken");
                            target.HpHealed += GetInt(pStat, "hp_healed");
                            target.FinalHp = GetInt(pStat, "current_hp");
                            target.FinalMaxHp = GetInt(pStat, "max_hp");

                            if (!target.IsMe)
                            {
                                continue;
                            }
                            if (pStat.TryGetProperty("card_choices", out var ccArr) && ccArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (JsonElement cc in ccArr.EnumerateArray())
                                {
                                    if (!cc.TryGetProperty("card", out var cardObj))
                                    {
                                        continue;
                                    }
                                    string cid = NormalizeModelId(GetString(cardObj, "id"));
                                    if (string.IsNullOrEmpty(cid))
                                    {
                                        continue;
                                    }
                                    summary.LocalCardChoices.Add(new CardChoiceRecord
                                    {
                                        CardId = cid,
                                        Upgraded = GetInt(cardObj, "current_upgrade_level") > 0,
                                        WasPicked = cc.TryGetProperty("was_picked", out var wp) && wp.ValueKind == JsonValueKind.True,
                                        Floor = floor,
                                    });
                                }
                            }
                            if (pStat.TryGetProperty("rest_site_choices", out var rsArr) && rsArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (JsonElement rs in rsArr.EnumerateArray())
                                {
                                    if (rs.ValueKind == JsonValueKind.String)
                                    {
                                        string opt = rs.GetString() ?? "";
                                        if (!string.IsNullOrEmpty(opt))
                                        {
                                            summary.LocalRestChoices.Add(new RestChoiceRecord
                                            {
                                                OptionId = opt.ToUpperInvariant(),
                                                Floor = floor,
                                                Hp = target.FinalHp,
                                                MaxHp = target.FinalMaxHp,
                                            });
                                        }
                                    }
                                }
                            }
                            if (pStat.TryGetProperty("upgraded_cards", out var upArr) && upArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (JsonElement uc in upArr.EnumerateArray())
                                {
                                    string uid = uc.ValueKind == JsonValueKind.String
                                        ? NormalizeModelId(uc.GetString())
                                        : NormalizeModelId(GetString(uc, "id"));
                                    if (!string.IsNullOrEmpty(uid))
                                    {
                                        summary.LocalUpgradedCards.Add(uid);
                                    }
                                }
                            }
                            if (pStat.TryGetProperty("cards_removed", out var rmArr) && rmArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (JsonElement rcEl in rmArr.EnumerateArray())
                                {
                                    string rmid = rcEl.ValueKind == JsonValueKind.String
                                        ? NormalizeModelId(rcEl.GetString())
                                        : NormalizeModelId(GetString(rcEl, "id"));
                                    if (!string.IsNullOrEmpty(rmid))
                                    {
                                        summary.LocalRemovedCards.Add(rmid);
                                    }
                                }
                            }
                            CollectShopArray(pStat, "bought_relics", "Relic", floor, summary.LocalShopBuys);
                            CollectShopArray(pStat, "bought_potions", "Potion", floor, summary.LocalShopBuys);
                            CollectShopArray(pStat, "bought_colorless", "Card", floor, summary.LocalShopBuys);
                        }
                    }
                }
            }

            summary.Floor = floor;
            summary.Act = Math.Max(1, actsVisited);
            summary.HasModdedContent = DetectModded(summary, vocab);
            return summary;
        }
        catch
        {
            return null;
        }
    }

    private static void CollectShopArray(JsonElement pStat, string propName, string kind, int floor, List<ShopBuyRecord> dest)
    {
        if (!pStat.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        foreach (JsonElement item in arr.EnumerateArray())
        {
            string id = item.ValueKind == JsonValueKind.String
                ? NormalizeModelId(item.GetString())
                : NormalizeModelId(GetString(item, "id"));
            if (!string.IsNullOrEmpty(id))
            {
                dest.Add(new ShopBuyRecord { Kind = kind, ItemId = id, Floor = floor });
            }
        }
    }

    private static string NormalizeRoomName(string raw)
    {
        return raw.Trim().ToLowerInvariant() switch
        {
            "monster" => "Monster",
            "elite" => "Elite",
            "boss" => "Boss",
            "shop" => "Shop",
            "rest_site" or "restsite" => "RestSite",
            "treasure" => "Treasure",
            "unknown" => "Unknown",
            _ => raw,
        };
    }

    private static string CapitalizeMode(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Standard";
        }
        string s = raw.Trim();
        return char.ToUpperInvariant(s[0]) + (s.Length > 1 ? s.Substring(1).ToLowerInvariant() : "");
    }

    public static bool DetectModded(WhoCarriedSummary summary, VanillaVocabSets vocab)
    {
        if (!vocab.IsLoaded)
        {
            return false;
        }
        foreach (PlayerRunStats p in summary.Players)
        {
            if (!vocab.IsVanillaCharacter(p.Character))
            {
                return true;
            }
            foreach (DeckCardEntry c in p.Deck)
            {
                if (!vocab.IsVanillaCard(c.Id))
                {
                    return true;
                }
            }
            foreach (string r in p.Relics)
            {
                if (!vocab.IsVanillaRelic(r))
                {
                    return true;
                }
            }
        }
        foreach (CardChoiceRecord cc in summary.LocalCardChoices)
        {
            if (!vocab.IsVanillaCard(cc.CardId))
            {
                return true;
            }
        }
        return false;
    }

    public static AggregatedReport BuildReport(IReadOnlyList<WhoCarriedSummary> allRuns, AnalyticsFilter filter)
    {
        AggregatedReport report = new AggregatedReport
        {
            TotalLoadedRuns = allRuns.Count,
        };

        HashSet<string> chars = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (WhoCarriedSummary r in allRuns)
        {
            if (filter.VanillaOnly && r.HasModdedContent)
            {
                continue;
            }
            PlayerRunStats? me = r.GetLocalPlayer();
            if (me != null && !string.IsNullOrEmpty(me.Character))
            {
                chars.Add(me.Character);
            }
        }
        report.AvailableCharacters = chars.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();

        List<WhoCarriedSummary> filtered = new List<WhoCarriedSummary>();
        foreach (WhoCarriedSummary r in allRuns)
        {
            if (filter.VanillaOnly && r.HasModdedContent)
            {
                continue;
            }
            if (filter.Mode == RunModeFilter.Solo && r.IsMultiplayer)
            {
                continue;
            }
            if (filter.Mode == RunModeFilter.Coop && !r.IsMultiplayer)
            {
                continue;
            }
            bool isWin = string.Equals(r.Outcome, "VICTORY", StringComparison.OrdinalIgnoreCase);
            bool isLoss = string.Equals(r.Outcome, "DEFEAT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Outcome, "ABANDONED", StringComparison.OrdinalIgnoreCase);
            if (filter.Outcome == OutcomeFilter.Victory && !isWin)
            {
                continue;
            }
            if (filter.Outcome == OutcomeFilter.Defeat && !isLoss)
            {
                continue;
            }
            PlayerRunStats? me = r.GetLocalPlayer();
            if (!string.IsNullOrWhiteSpace(filter.Character)
                && !string.Equals(filter.Character, "ALL", StringComparison.OrdinalIgnoreCase))
            {
                if (me == null || !string.Equals(me.Character, filter.Character, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }
            filtered.Add(r);
        }

        report.FilteredRunsCount = filtered.Count;
        report.Runs = filtered;

        Dictionary<string, CharacterStatRow> byChar = new Dictionary<string, CharacterStatRow>(StringComparer.OrdinalIgnoreCase);
        Dictionary<int, AscensionStatRow> byAsc = new Dictionary<int, AscensionStatRow>();
        Dictionary<string, TeammateStatRow> byTeammate = new Dictionary<string, TeammateStatRow>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, CardStatRow> byCard = new Dictionary<string, CardStatRow>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> upgradedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> removedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> mapCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> shopCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, int> damageCardTotals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        long floorSum = 0;
        long deckSizeSum = 0;
        int deckRunCount = 0;
        List<double> healPctList = new List<double>();

        foreach (WhoCarriedSummary r in filtered)
        {
            bool isWin = string.Equals(r.Outcome, "VICTORY", StringComparison.OrdinalIgnoreCase);
            bool isFinished = isWin
                || string.Equals(r.Outcome, "DEFEAT", StringComparison.OrdinalIgnoreCase)
                || string.Equals(r.Outcome, "ABANDONED", StringComparison.OrdinalIgnoreCase);

            floorSum += r.Floor;
            if (isFinished)
            {
                report.FinishedRuns++;
                if (isWin) report.Wins++;
                if (r.IsMultiplayer)
                {
                    report.CoopFinished++;
                    if (isWin) report.CoopWins++;
                }
                else
                {
                    report.SoloFinished++;
                    if (isWin) report.SoloWins++;
                }
            }

            PlayerRunStats? me = r.GetLocalPlayer();
            string myChar = me?.Character ?? "UNKNOWN";
            if (!byChar.TryGetValue(myChar, out var crow))
            {
                crow = new CharacterStatRow { Character = myChar };
                byChar[myChar] = crow;
            }
            crow.Total++;
            crow.AvgFloor += r.Floor;
            if (isFinished)
            {
                crow.Finished++;
                if (isWin) crow.Wins++;
            }

            if (isFinished)
            {
                if (!byAsc.TryGetValue(r.Ascension, out var arow))
                {
                    arow = new AscensionStatRow { Ascension = r.Ascension };
                    byAsc[r.Ascension] = arow;
                }
                arow.Finished++;
                if (isWin) arow.Wins++;
            }

            if (me != null)
            {
                if (me.Deck.Count > 0)
                {
                    deckSizeSum += me.Deck.Count;
                    deckRunCount++;
                }
                if (r.HasCombatStats)
                {
                    report.CombatStatsRunCount++;
                    report.TotalAttacksPlayed += me.AttacksPlayed;
                    report.TotalSkillsPlayed += me.SkillsPlayed;
                    report.TotalPowersPlayed += me.PowersPlayed;
                    report.TotalCardsPlayed += me.CardsPlayed;
                    foreach (var kv in me.DamageBySource)
                    {
                        damageCardTotals[kv.Key] = damageCardTotals.TryGetValue(kv.Key, out int cur) ? cur + kv.Value : kv.Value;
                    }
                }
            }

            if (r.IsMultiplayer)
            {
                PlayerRunStats? mvp = r.GetMvpPlayer();
                foreach (PlayerRunStats p in r.Players)
                {
                    if (p.IsMe) continue;
                    string tKey = p.PlayerId > 1000 ? p.PlayerId.ToString() : (string.IsNullOrWhiteSpace(p.PlayerName) ? p.Character : p.PlayerName);
                    if (!byTeammate.TryGetValue(tKey, out var trow))
                    {
                        trow = new TeammateStatRow
                        {
                            PlayerId = p.PlayerId,
                            PlayerName = string.IsNullOrWhiteSpace(p.PlayerName) ? p.Character : p.PlayerName,
                        };
                        byTeammate[tKey] = trow;
                    }
                    else if (p.PlayerName.Length > 0 && !p.PlayerName.StartsWith("队友", StringComparison.Ordinal))
                    {
                        trow.PlayerName = p.PlayerName;
                    }
                    trow.Runs++;
                    if (isFinished)
                    {
                        trow.Finished++;
                        if (isWin) trow.Wins++;
                    }
                    if (r.HasCombatStats && ReferenceEquals(mvp, p) && p.TotalDamage > 0)
                    {
                        trow.Carries++;
                    }
                }
            }

            // Card choices grouped per floor/batch to approximate skip rate
            int lastChoiceFloor = int.MinValue;
            bool batchPickedAny = false;
            bool inBatch = false;
            foreach (CardChoiceRecord cc in r.LocalCardChoices)
            {
                if (!byCard.TryGetValue(cc.CardId, out var cs))
                {
                    cs = new CardStatRow { CardId = cc.CardId };
                    byCard[cc.CardId] = cs;
                }
                cs.Offered++;
                if (cc.WasPicked) cs.Picked++;

                if (!inBatch || cc.Floor != lastChoiceFloor)
                {
                    if (inBatch)
                    {
                        report.CardChoiceEvents++;
                        if (!batchPickedAny) report.CardSkippedEvents++;
                    }
                    inBatch = true;
                    lastChoiceFloor = cc.Floor;
                    batchPickedAny = cc.WasPicked;
                }
                else
                {
                    batchPickedAny |= cc.WasPicked;
                }
            }
            if (inBatch)
            {
                report.CardChoiceEvents++;
                if (!batchPickedAny) report.CardSkippedEvents++;
            }

            foreach (RestChoiceRecord rc in r.LocalRestChoices)
            {
                string opt = rc.OptionId.ToUpperInvariant();
                if (opt == "SMITH") report.RestSmithCount++;
                else if (opt == "HEAL")
                {
                    report.RestHealCount++;
                    if (rc.MaxHp > 0 && rc.Hp > 0)
                    {
                        healPctList.Add(100.0 * rc.Hp / rc.MaxHp);
                    }
                }
                else report.RestOtherCount++;
            }

            foreach (string uc in r.LocalUpgradedCards)
            {
                upgradedCounts[uc] = upgradedCounts.TryGetValue(uc, out int c) ? c + 1 : 1;
            }
            foreach (string rmc in r.LocalRemovedCards)
            {
                removedCounts[rmc] = removedCounts.TryGetValue(rmc, out int c) ? c + 1 : 1;
            }
            foreach (var kv in r.LocalMapRooms)
            {
                mapCounts[kv.Key] = mapCounts.TryGetValue(kv.Key, out int c) ? c + kv.Value : kv.Value;
            }
            foreach (var sb in r.LocalShopBuys)
            {
                shopCounts[sb.Kind] = shopCounts.TryGetValue(sb.Kind, out int c) ? c + 1 : 1;
            }
        }

        report.AvgFloor = filtered.Count > 0 ? (double)floorSum / filtered.Count : 0.0;
        report.AvgDeckSize = deckRunCount > 0 ? (double)deckSizeSum / deckRunCount : 0.0;
        report.AvgHealHpPct = healPctList.Count > 0 ? healPctList.Average() : 0.0;

        foreach (CharacterStatRow crow in byChar.Values)
        {
            if (crow.Total > 0) crow.AvgFloor /= crow.Total;
        }
        report.CharacterStats = byChar.Values.OrderByDescending(c => c.Total).ThenByDescending(c => c.WinRate).ToList();
        report.AscensionStats = byAsc.Values.OrderBy(a => a.Ascension).ToList();
        report.TeammateStats = byTeammate.Values.OrderByDescending(t => t.Runs).ThenByDescending(t => t.WinRate).ToList();

        IEnumerable<CardStatRow> cardQuery = byCard.Values;
        report.CardStats = filter.CardSort switch
        {
            CardSortMode.PickRateAsc => cardQuery.OrderBy(c => c.PickRate).ThenByDescending(c => c.Offered).ToList(),
            CardSortMode.OfferedDesc => cardQuery.OrderByDescending(c => c.Offered).ThenByDescending(c => c.PickRate).ToList(),
            _ => cardQuery.OrderByDescending(c => c.PickRate).ThenByDescending(c => c.Offered).ToList(),
        };

        report.TopUpgradedCards = TopCounts(upgradedCounts, 12);
        report.TopRemovedCards = TopCounts(removedCounts, 12);
        report.MapRoomCounts = TopCounts(mapCounts, 12);
        report.ShopBuyCounts = TopCounts(shopCounts, 10);
        report.TopDamageCards = TopCounts(damageCardTotals, 15);
        return report;
    }

    private static List<NameCountRow> TopCounts(Dictionary<string, int> map, int limit)
    {
        return map.Select(kv => new NameCountRow { Name = kv.Key, Count = kv.Value })
            .OrderByDescending(x => x.Count)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    private static string? GetString(JsonElement obj, string prop)
    {
        return obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static int GetInt(JsonElement obj, string prop, int fallback = 0)
    {
        if (obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int res))
        {
            return res;
        }
        return fallback;
    }

    private static long GetLong(JsonElement obj, string prop, long fallback = 0)
    {
        if (obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long res))
        {
            return res;
        }
        return fallback;
    }

    private static ulong GetULong(JsonElement obj, string prop, ulong fallback = 0)
    {
        if (obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out ulong res))
        {
            return res;
        }
        return fallback;
    }

    private static double GetDouble(JsonElement obj, string prop, double fallback = 0.0)
    {
        if (obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double res))
        {
            return res;
        }
        return fallback;
    }
}
