using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using SpireAdvisor;
using SpireStyleRecorder.Stats;

namespace SpireStyleRecorder.Telemetry;

/// <summary>
/// Opt-in, anonymized background run telemetry uploader for SpireStyleRecorder.
/// Strips all player names, Steam IDs, and local paths before gzip+POSTing to the configured endpoint.
/// </summary>
internal static class TelemetryUploader
{
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        HttpClient c = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        c.DefaultRequestHeaders.UserAgent.ParseAdd($"SpireStyleRecorder/{Entry.Version}");
        return c;
    }

    private static readonly ConcurrentDictionary<string, byte> SentRunHashes = new(StringComparer.OrdinalIgnoreCase);

    public static void EnqueueRun(
        RecorderConfig cfg,
        WhoCarriedSummary summary,
        uint vocabHash,
        int humanSteps,
        int attempts)
    {
        try
        {
            if (!cfg.TelemetryEnabled || string.IsNullOrWhiteSpace(cfg.TelemetryEndpoint))
            {
                return;
            }
            if (summary.Outcome is not ("VICTORY" or "DEFEAT" or "ABANDONED"))
            {
                return;
            }
            if (cfg.TelemetryOnlyVanilla && summary.HasModdedContent)
            {
                return;
            }

            PlayerRunStats? me = summary.GetLocalPlayer();
            if (me == null)
            {
                return;
            }

            string clientId = !string.IsNullOrWhiteSpace(cfg.TelemetryClientId)
                ? cfg.TelemetryClientId
                : Guid.NewGuid().ToString("N");
            string character = AnalyticsAggregator.NormalizeCharacterId(me.Character);
            string runHash = ComputeRunHash(clientId, summary.Seed, summary.StartTimeUnix, character, summary.Floor, summary.Outcome);
            if (!SentRunHashes.TryAdd(runHash, 1))
            {
                return;
            }

            JsonObject payload = BuildAnonymizedPayload(summary, me, clientId, runHash, character, vocabHash, humanSteps, attempts);
            string endpoint = cfg.TelemetryEndpoint.TrimEnd('/') + "/v1/runs";
            string json = payload.ToJsonString();

            _ = Task.Run(() => SendAsync(endpoint, json, runHash));
        }
        catch (Exception e)
        {
            Log.Warn("Telemetry enqueue skipped: " + e.Message);
        }
    }

    private static JsonObject BuildAnonymizedPayload(
        WhoCarriedSummary summary,
        PlayerRunStats me,
        string clientId,
        string runHash,
        string character,
        uint vocabHash,
        int humanSteps,
        int attempts)
    {
        JsonArray deckArr = new JsonArray();
        foreach (DeckCardEntry c in me.Deck)
        {
            string cid = AnalyticsAggregator.NormalizeModelId(c.Id);
            if (string.IsNullOrEmpty(cid)) continue;
            deckArr.Add(new JsonObject
            {
                ["id"] = cid,
                ["upgraded"] = c.Upgraded,
            });
        }

        JsonArray relicArr = new JsonArray();
        foreach (string r in me.Relics)
        {
            string rid = AnalyticsAggregator.NormalizeModelId(r);
            if (!string.IsNullOrEmpty(rid)) relicArr.Add(rid);
        }

        JsonArray choiceArr = new JsonArray();
        foreach (CardChoiceRecord cc in summary.LocalCardChoices)
        {
            string cid = AnalyticsAggregator.NormalizeModelId(cc.CardId);
            if (string.IsNullOrEmpty(cid)) continue;
            choiceArr.Add(new JsonObject
            {
                ["card_id"] = cid,
                ["upgraded"] = cc.Upgraded,
                ["was_picked"] = cc.WasPicked,
                ["floor"] = cc.Floor,
            });
        }

        JsonArray restArr = new JsonArray();
        foreach (RestChoiceRecord rc in summary.LocalRestChoices)
        {
            restArr.Add(new JsonObject
            {
                ["option"] = rc.OptionId,
                ["floor"] = rc.Floor,
                ["hp"] = rc.Hp,
                ["max_hp"] = rc.MaxHp,
            });
        }

        JsonArray upArr = new JsonArray();
        foreach (string u in summary.LocalUpgradedCards)
        {
            upArr.Add(AnalyticsAggregator.NormalizeModelId(u));
        }

        JsonArray rmArr = new JsonArray();
        foreach (string r in summary.LocalRemovedCards)
        {
            rmArr.Add(AnalyticsAggregator.NormalizeModelId(r));
        }

        JsonObject mapObj = new JsonObject();
        foreach (KeyValuePair<string, int> kv in summary.LocalMapRooms)
        {
            mapObj[kv.Key] = kv.Value;
        }

        JsonArray shopArr = new JsonArray();
        foreach (ShopBuyRecord sb in summary.LocalShopBuys)
        {
            shopArr.Add(new JsonObject
            {
                ["kind"] = sb.Kind,
                ["item_id"] = AnalyticsAggregator.NormalizeModelId(sb.ItemId),
                ["floor"] = sb.Floor,
            });
        }

        return new JsonObject
        {
            ["client_id"] = clientId,
            ["run_hash"] = runHash,
            ["recorder_version"] = Entry.Version,
            ["game_version"] = summary.GameVersion,
            ["vocab_hash"] = $"0x{vocabHash:X8}",
            ["seed"] = summary.Seed ?? "",
            ["start_time_unix"] = summary.StartTimeUnix,
            ["character"] = character,
            ["ascension"] = summary.Ascension,
            ["game_mode"] = summary.GameMode,
            ["outcome"] = summary.Outcome,
            ["floor"] = summary.Floor,
            ["act"] = summary.Act,
            ["is_multiplayer"] = summary.IsMultiplayer,
            ["player_count"] = Math.Max(1, summary.Players.Count),
            ["has_modded"] = summary.HasModdedContent,
            ["duration_sec"] = summary.DurationSec,
            ["killed_by"] = AnalyticsAggregator.NormalizeModelId(summary.KilledBy),
            ["total_damage"] = me.TotalDamage,
            ["block_generated"] = me.BlockGenerated,
            ["damage_taken"] = me.DamageTaken,
            ["hp_healed"] = me.HpHealed,
            ["cards_played"] = me.CardsPlayed,
            ["deck_size"] = me.Deck.Count,
            ["human_steps"] = humanSteps,
            ["attempts"] = Math.Max(1, attempts),
            ["deck"] = deckArr,
            ["relics"] = relicArr,
            ["card_choices"] = choiceArr,
            ["rest_choices"] = restArr,
            ["upgraded_cards"] = upArr,
            ["removed_cards"] = rmArr,
            ["map_rooms"] = mapObj,
            ["shop_buys"] = shopArr,
        };
    }

    private static async Task SendAsync(string url, string json, string runHash)
    {
        try
        {
            byte[] raw = Encoding.UTF8.GetBytes(json);
            using MemoryStream ms = new MemoryStream();
            using (GZipStream gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                gz.Write(raw, 0, raw.Length);
            }
            byte[] gzBytes = ms.ToArray();

            using ByteArrayContent content = new ByteArrayContent(gzBytes);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            content.Headers.ContentEncoding.Add("gzip");

            using HttpRequestMessage req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = content,
            };
            using HttpResponseMessage resp = await Http.SendAsync(req).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                SentRunHashes.TryRemove(runHash, out _);
                Log.Warn($"Telemetry upload HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})");
            }
            else
            {
                Log.Info($"Telemetry uploaded anonymized run {runHash.Substring(0, 12)} ({gzBytes.Length} B gz)");
            }
        }
        catch (Exception e)
        {
            SentRunHashes.TryRemove(runHash, out _);
            Log.Warn("Telemetry upload failed (ignored cleanly): " + e.Message);
        }
    }

    private static string ComputeRunHash(
        string clientId,
        string? seed,
        long startUnix,
        string character,
        int floor,
        string outcome)
    {
        string raw = $"{clientId}|{seed ?? ""}|{startUnix}|{character}|{floor}|{outcome}";
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }
}
