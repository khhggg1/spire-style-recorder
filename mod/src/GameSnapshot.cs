using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireHost.Driver;

namespace SpireStyleRecorder;

internal static class GameSnapshot
{
    public static string GetRunSeed(RunState run)
    {
        try
        {
            return run.Rng?.StringSeed?.Trim() ?? "";
        }
        catch
        {
            return "";
        }
    }

    public static JsonObject BuildRunMeta(
        string runId,
        string gameVersion,
        uint vocabHash,
        int effectiveResetFlags,
        RunState run,
        EpisodeCounters counters,
        string outcome,
        DateTimeOffset startedAt,
        int humanSteps,
        int unmatchedSteps,
        int maxAttempt,
        int lastStepId = 0,
        int lastSerial = 0)
    {
        Player? p = run.Players.Count > 0 ? run.Players[0] : null;
        string charId = p?.Character?.Id?.Entry ?? "UNKNOWN";

        JsonArray deckArr = new JsonArray();
        JsonArray relicArr = new JsonArray();
        JsonArray potionArr = new JsonArray();
        if (p != null)
        {
            try
            {
                foreach (CardModel c in p.Deck.Cards)
                {
                    deckArr.Add(new JsonObject
                    {
                        ["id"] = c.Id.Entry,
                        ["upgraded"] = c.IsUpgraded,
                    });
                }
            }
            catch { }

            try
            {
                foreach (RelicModel r in p.Relics)
                {
                    relicArr.Add(r.Id.Entry);
                }
            }
            catch { }

            try
            {
                foreach (PotionModel? pot in p.PotionSlots)
                {
                    if (pot != null)
                    {
                        potionArr.Add(pot.Id.Entry);
                    }
                }
            }
            catch { }
        }

        string roomType = "";
        try { roomType = run.CurrentRoom?.RoomType.ToString() ?? ""; } catch { }

        return new JsonObject
        {
            ["run_id"] = runId,
            ["recorder_version"] = Entry.Version,
            ["game_version"] = gameVersion,
            ["seed"] = GetRunSeed(run),
            ["vocab_hash"] = $"0x{vocabHash:X8}",
            ["reset_flags"] = effectiveResetFlags,
            ["character"] = Labels.NormalizeCharacterId(charId),
            ["character_raw"] = charId,
            ["ascension"] = run.AscensionLevel,
            ["game_mode"] = run.GameMode.ToString(),
            ["started_at"] = startedAt.ToString("o"),
            ["updated_at"] = DateTimeOffset.Now.ToString("o"),
            ["duration_sec"] = Math.Round((DateTimeOffset.Now - startedAt).TotalSeconds, 1),
            ["outcome"] = outcome,
            ["act"] = run.CurrentActIndex + 1,
            ["floor"] = run.TotalFloor,
            ["last_room_type"] = roomType,
            ["hp"] = p?.Creature.CurrentHp ?? 0,
            ["max_hp"] = p?.Creature.MaxHp ?? 0,
            ["gold"] = p?.Gold ?? 0,
            ["combats_won"] = counters.CombatsWon,
            ["elites_won"] = counters.ElitesWon,
            ["bosses_won"] = counters.BossesWon,
            ["human_steps"] = humanSteps,
            ["unmatched_steps"] = unmatchedSteps,
            ["last_step_id"] = lastStepId,
            ["last_serial"] = lastSerial,
            ["attempts"] = maxAttempt,
            ["deck"] = deckArr,
            ["relics"] = relicArr,
            ["potions"] = potionArr,
        };
    }

    public static JsonObject BuildStepContext(RunState run, Player p, Decision d)
    {
        JsonArray deckIds = new JsonArray();
        try
        {
            foreach (CardModel c in p.Deck.Cards)
            {
                deckIds.Add(c.IsUpgraded ? c.Id.Entry + "+" : c.Id.Entry);
            }
        }
        catch { }

        JsonArray relicIds = new JsonArray();
        try
        {
            foreach (RelicModel r in p.Relics)
            {
                relicIds.Add(r.Id.Entry);
            }
        }
        catch { }

        JsonArray potionIds = new JsonArray();
        try
        {
            foreach (PotionModel? pot in p.PotionSlots)
            {
                potionIds.Add(pot?.Id.Entry ?? "");
            }
        }
        catch { }

        string roomType = "";
        try { roomType = run.CurrentRoom?.RoomType.ToString() ?? ""; } catch { }

        JsonObject ctx = new JsonObject
        {
            ["character"] = Labels.NormalizeCharacterId(p.Character?.Id?.Entry),
            ["ascension"] = run.AscensionLevel,
            ["game_mode"] = run.GameMode.ToString(),
            ["act"] = run.CurrentActIndex + 1,
            ["floor"] = run.TotalFloor,
            ["room_type"] = roomType,
            ["hp"] = p.Creature.CurrentHp,
            ["max_hp"] = p.Creature.MaxHp,
            ["gold"] = p.Gold,
            ["deck_size"] = deckIds.Count,
            ["deck_ids"] = deckIds,
            ["relic_ids"] = relicIds,
            ["potion_ids"] = potionIds,
        };

        if (d.Context is CardSelectContext sc)
        {
            ctx["card_select_kind"] = sc.Kind.ToString();
        }

        try
        {
            bool inCombat = CombatManager.Instance.IsInProgress && run.CurrentRoom is CombatRoom;
            ctx["in_combat"] = inCombat;
            if (inCombat && run.CurrentRoom is CombatRoom cr && cr.CombatState is CombatState cs)
            {
                ctx["combat_round"] = cs.RoundNumber;
                PlayerCombatState? pcs = p.PlayerCombatState;
                if (pcs != null)
                {
                    ctx["energy"] = pcs.Energy;
                    JsonArray hand = new JsonArray();
                    foreach (CardModel hc in pcs.Hand.Cards)
                    {
                        hand.Add(hc.IsUpgraded ? hc.Id.Entry + "+" : hc.Id.Entry);
                    }
                    ctx["hand_ids"] = hand;
                }
                JsonArray enemies = new JsonArray();
                foreach (Creature c in cs.Creatures)
                {
                    if (!c.IsEnemy)
                    {
                        continue;
                    }
                    enemies.Add(new JsonObject
                    {
                        ["id"] = c.Monster?.Id?.Entry ?? c.Name,
                        ["alive"] = c.IsAlive,
                        ["hp"] = c.CurrentHp,
                        ["max_hp"] = c.MaxHp,
                        ["block"] = c.Block,
                    });
                }
                ctx["enemies"] = enemies;
            }
        }
        catch { }

        return ctx;
    }

    public static JsonArray BuildCandidates(Decision d, IReadOnlyList<string> labels)
    {
        JsonArray arr = new JsonArray();
        for (int i = 0; i < d.Actions.Count; i++)
        {
            LegalAction a = d.Actions[i];
            JsonObject obj = new JsonObject
            {
                ["row"] = i,
                ["verb"] = a.Verb.ToString(),
                ["label"] = i < labels.Count ? labels[i] : a.Verb.ToString(),
            };
            try
            {
                AttachActionMeta(obj, a);
            }
            catch { }
            arr.Add(obj);
        }
        return arr;
    }

    private static void AttachActionMeta(JsonObject obj, LegalAction a)
    {
        switch (a.Source.Kind)
        {
            case RefKind.Card:
            {
                CardModel? c = a.Source.Card;
                if (c != null)
                {
                    obj["card_id"] = c.Id.Entry;
                    obj["card_upgraded"] = c.IsUpgraded;
                }
                break;
            }
            case RefKind.PotionSlot:
            {
                Player owner = a.Source.PotionOwner;
                int slot = a.Source.Index;
                if (slot >= 0 && slot < owner.PotionSlots.Count && owner.PotionSlots[slot] is PotionModel pot)
                {
                    obj["potion_id"] = pot.Id.Entry;
                }
                break;
            }
            case RefKind.MapPoint:
            {
                var mp = a.Source.MapPoint;
                obj["map_row"] = mp.coord.row + 1;
                obj["map_col"] = mp.coord.col;
                obj["map_type"] = mp.PointType.ToString();
                break;
            }
            case RefKind.ShopEntry:
            {
                MerchantEntry se = a.Source.ShopEntry;
                obj["shop_price"] = se.Cost;
                switch (se)
                {
                    case MerchantCardEntry ce when ce.CreationResult != null:
                        obj["shop_kind"] = "Card";
                        obj["card_id"] = ce.CreationResult.Card.Id.Entry;
                        obj["card_upgraded"] = ce.CreationResult.Card.IsUpgraded;
                        break;
                    case MerchantRelicEntry re when re.Model != null:
                        obj["shop_kind"] = "Relic";
                        obj["relic_id"] = re.Model.Id.Entry;
                        break;
                    case MerchantPotionEntry pe when pe.Model != null:
                        obj["shop_kind"] = "Potion";
                        obj["potion_id"] = pe.Model.Id.Entry;
                        break;
                    case MerchantCardRemovalEntry:
                        obj["shop_kind"] = "Removal";
                        break;
                }
                break;
            }
            case RefKind.RestOption:
            {
                obj["rest_id"] = a.Source.RestOption.OptionId;
                break;
            }
            case RefKind.EventOption:
            {
                obj["event_opt_index"] = a.Source.Index;
                obj["event_opt_key"] = a.Source.EventOption.TextKey;
                break;
            }
            case RefKind.Reward:
            {
                Reward rw = a.Source.Reward;
                obj["reward_type"] = rw.GetType().Name;
                if (rw is RelicReward rr && rr.Relic != null)
                {
                    obj["relic_id"] = rr.Relic.Id.Entry;
                }
                else if (rw is PotionReward pr && pr.Potion != null)
                {
                    obj["potion_id"] = pr.Potion.Id.Entry;
                }
                else if (rw is GoldReward gr)
                {
                    obj["gold_amount"] = gr.Amount;
                }
                break;
            }
            case RefKind.CardRewardAlt:
            {
                obj["alt_id"] = a.Source.CardRewardAlt.OptionId;
                break;
            }
            case RefKind.TreasureRelic:
            {
                obj["relic_id"] = a.Source.Relic.Id.Entry;
                break;
            }
        }

        if (!a.Target.IsNone && a.Target.Kind == RefKind.Creature)
        {
            Creature t = a.Target.Creature;
            obj["target_id"] = t.IsPlayer ? "SELF" : (t.Monster?.Id?.Entry ?? t.Name);
        }
    }
}
