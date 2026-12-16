using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SpireStyleRecorder.Stats;

public sealed record CardOwnerInfo(string CharacterId, string PoolKind);

/// <summary>
/// Thread-safe, Godot-free index mapping every card ID to its owning character or special pool
/// (COLORLESS, EVENT, CURSE, STATUS, TOKEN, QUEST, OTHER).
/// </summary>
public sealed class CardPoolIndex
{
    private readonly ConcurrentDictionary<string, CardOwnerInfo> _live = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CardOwnerInfo> _disk = new(StringComparer.OrdinalIgnoreCase);

    public int LiveEntryCount => _live.Count;

    public int DiskEntryCount => _disk.Count;

    public static bool IsPseudoCharacter(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId))
        {
            return false;
        }
        string norm = AnalyticsAggregator.NormalizeCharacterId(rawId);
        return norm is "RANDOM_CHARACTER" or "ROTATING_CHARACTER" or "DEPRECATED_CHARACTER" or "DEPRIVED" or "MOCK_CHARACTER"
            || norm.Contains("RANDOM_CHARACTER", StringComparison.Ordinal)
            || norm.Contains("ROTATING_CHARACTER", StringComparison.Ordinal)
            || norm.Contains("DEPRECATED_CHARACTER", StringComparison.Ordinal);
    }

    public void ClearLive()
    {
        _live.Clear();
    }

    public void SetLive(string cardId, string characterId, string poolKind, bool overwrite = true)
    {
        string normCard = AnalyticsAggregator.NormalizeModelId(cardId).ToUpperInvariant();
        if (string.IsNullOrEmpty(normCard))
        {
            return;
        }
        string normChar = string.IsNullOrEmpty(characterId)
            ? ""
            : AnalyticsAggregator.NormalizeCharacterId(characterId);
        if (string.Equals(poolKind, "CHARACTER", StringComparison.OrdinalIgnoreCase) && IsPseudoCharacter(normChar))
        {
            return;
        }
        CardOwnerInfo info = new CardOwnerInfo(normChar, poolKind);
        if (overwrite)
        {
            _live[normCard] = info;
        }
        else
        {
            _live.TryAdd(normCard, info);
        }
    }

    public void LoadFromVocabAndLoc(string? vocabDir, ZhLocalizationIndex? locIndex)
    {
        if (!string.IsNullOrWhiteSpace(vocabDir))
        {
            LoadFromCatalogFiles(Path.Combine(vocabDir, "vocab.json"), Path.Combine(vocabDir, "catalog.json"));
        }

        if (locIndex != null)
        {
            foreach (KeyValuePair<string, string> kv in locIndex.ModPckCardOwners)
            {
                string cardId = AnalyticsAggregator.NormalizeModelId(kv.Key).ToUpperInvariant();
                string charId = AnalyticsAggregator.NormalizeCharacterId(kv.Value);
                if (!string.IsNullOrEmpty(cardId) && !string.IsNullOrEmpty(charId))
                {
                    _disk.TryAdd(cardId, new CardOwnerInfo(charId, "CHARACTER"));
                }
            }
        }
    }

    private void LoadFromCatalogFiles(string vocabPath, string catalogPath)
    {
        if (!File.Exists(vocabPath) || !File.Exists(catalogPath))
        {
            return;
        }
        try
        {
            List<string> cardIdsByIdx = new List<string>();
            using (JsonDocument vDoc = JsonDocument.Parse(File.ReadAllBytes(vocabPath)))
            {
                if (vDoc.RootElement.TryGetProperty("categories", out JsonElement cats)
                    && cats.TryGetProperty("card", out JsonElement cardCat)
                    && cardCat.TryGetProperty("entries", out JsonElement entries)
                    && entries.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement el in entries.EnumerateArray())
                    {
                        cardIdsByIdx.Add(el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "") : "");
                    }
                }
            }

            if (cardIdsByIdx.Count == 0)
            {
                return;
            }

            using JsonDocument cDoc = JsonDocument.Parse(File.ReadAllBytes(catalogPath));
            if (!cDoc.RootElement.TryGetProperty("categories", out JsonElement catRoot)
                || !catRoot.TryGetProperty("card", out JsonElement cardDict)
                || cardDict.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (JsonProperty prop in cardDict.EnumerateObject())
            {
                if (!int.TryParse(prop.Name, out int idx) || idx < 0 || idx >= cardIdsByIdx.Count)
                {
                    continue;
                }
                string rawCardId = cardIdsByIdx[idx];
                if (string.IsNullOrWhiteSpace(rawCardId) || rawCardId.StartsWith("<", StringComparison.Ordinal))
                {
                    continue;
                }
                string normCardId = AnalyticsAggregator.NormalizeModelId(rawCardId).ToUpperInvariant();

                JsonElement row = prop.Value;
                if (row.ValueKind == JsonValueKind.Array)
                {
                    if (row.GetArrayLength() == 0)
                    {
                        continue;
                    }
                    row = row[0];
                }
                if (row.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string charStr = "";
                if (row.TryGetProperty("character", out JsonElement chEl) && chEl.ValueKind == JsonValueKind.String)
                {
                    charStr = chEl.GetString() ?? "";
                }
                string poolStr = "";
                if (row.TryGetProperty("pool", out JsonElement plEl) && plEl.ValueKind == JsonValueKind.String)
                {
                    poolStr = plEl.GetString() ?? "";
                }

                CardOwnerInfo info;
                if (!string.IsNullOrWhiteSpace(charStr))
                {
                    info = new CardOwnerInfo(AnalyticsAggregator.NormalizeCharacterId(charStr), "CHARACTER");
                }
                else
                {
                    info = new CardOwnerInfo("", MapPoolKind(poolStr));
                }

                _disk[normCardId] = info;
            }
        }
        catch
        {
            // Keep partial pool mapping cleanly
        }
    }

    public bool TryGetOwner(string cardId, out CardOwnerInfo? info)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(cardId).ToUpperInvariant();
        if (string.IsNullOrEmpty(norm))
        {
            info = null;
            return false;
        }
        if (_live.TryGetValue(norm, out info))
        {
            return true;
        }
        if (_disk.TryGetValue(norm, out info))
        {
            return true;
        }
        info = null;
        return false;
    }

    public bool IsOwnedByCharacter(string cardId, string selectedCharacter)
    {
        string sel = AnalyticsAggregator.NormalizeCharacterId(selectedCharacter);
        string cid = AnalyticsAggregator.NormalizeModelId(cardId).ToUpperInvariant();
        if (string.IsNullOrEmpty(sel) || string.IsNullOrEmpty(cid))
        {
            return false;
        }

        if (TryGetOwner(cid, out CardOwnerInfo? info) && info != null)
        {
            if (!string.Equals(info.PoolKind, "CHARACTER", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return CharactersEquivalent(info.CharacterId, sel);
        }

        // Fallback for uninstalled/historical mod cards not present in vocab or current .pck scan
        string cardNs = ExtractModNamespace(cid, "_CARD_");
        string charNs = ExtractModNamespace(sel, "_CHARACTER_");
        if (!string.IsNullOrEmpty(cardNs) && !string.IsNullOrEmpty(charNs))
        {
            return ModNamespacesEquivalent(cardNs, charNs);
        }

        return false;
    }

    public bool IsAnyCharacterCard(string cardId)
    {
        string cid = AnalyticsAggregator.NormalizeModelId(cardId).ToUpperInvariant();
        if (string.IsNullOrEmpty(cid))
        {
            return false;
        }
        if (TryGetOwner(cid, out CardOwnerInfo? info) && info != null)
        {
            return string.Equals(info.PoolKind, "CHARACTER", StringComparison.OrdinalIgnoreCase);
        }
        return !string.IsNullOrEmpty(ExtractModNamespace(cid, "_CARD_"));
    }

    public static string GetPoolLabelZh(string poolKind) => (poolKind ?? "").ToUpperInvariant() switch
    {
        "COLORLESS" => "无色",
        "EVENT" => "事件",
        "QUEST" => "任务",
        "CURSE" => "诅咒",
        "STATUS" => "状态",
        "TOKEN" => "衍生",
        _ => "其他",
    };

    public static string GetPoolLabel(string poolKind, bool chinese)
    {
        if (chinese)
        {
            return GetPoolLabelZh(poolKind);
        }
        return (poolKind ?? "").Trim().ToUpperInvariant() switch
        {
            "COLORLESS" => "Colorless",
            "EVENT" => "Event",
            "QUEST" => "Quest",
            "CURSE" => "Curse",
            "STATUS" => "Status",
            "TOKEN" => "Token",
            _ => "Other",
        };
    }

    private static bool CharactersEquivalent(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // Bridge equivalent mod IDs (e.g. CATFALL2-GUARDIAN_CHARACTER <-> GUARDIAN-GUARDIAN)
        string aCore = ExtractCharacterCore(a);
        string bCore = ExtractCharacterCore(b);
        return !string.IsNullOrEmpty(aCore) && string.Equals(aCore, bCore, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractCharacterCore(string ch)
    {
        if (ch.EndsWith("_CHARACTER", StringComparison.Ordinal))
        {
            ch = ch.Substring(0, ch.Length - "_CHARACTER".Length);
        }
        int dash = ch.IndexOf('-');
        if (dash >= 0 && dash + 1 < ch.Length)
        {
            ch = ch.Substring(dash + 1);
        }
        int tok = ch.IndexOf("_CHARACTER_", StringComparison.Ordinal);
        if (tok >= 0 && tok + "_CHARACTER_".Length < ch.Length)
        {
            ch = ch.Substring(tok + "_CHARACTER_".Length);
        }
        return ch.Replace("_", "");
    }

    private static string ExtractModNamespace(string id, string compoundToken)
    {
        int dash = id.IndexOf('-');
        if (dash > 0)
        {
            return id.Substring(0, dash);
        }
        int tok = id.IndexOf(compoundToken, StringComparison.Ordinal);
        if (tok > 0)
        {
            return id.Substring(0, tok);
        }
        return "";
    }

    private static bool ModNamespacesEquivalent(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        string normA = a.Replace("_", "");
        string normB = b.Replace("_", "");
        return string.Equals(normA, normB, StringComparison.OrdinalIgnoreCase);
    }

    private static string MapPoolKind(string pool)
    {
        return (pool ?? "").ToUpperInvariant() switch
        {
            "COLORLESS_CARD_POOL" => "COLORLESS",
            "EVENT_CARD_POOL" => "EVENT",
            "CURSE_CARD_POOL" => "CURSE",
            "STATUS_CARD_POOL" => "STATUS",
            "TOKEN_CARD_POOL" => "TOKEN",
            "QUEST_CARD_POOL" => "QUEST",
            _ => "OTHER",
        };
    }
}
