using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace SpireStyleRecorder.Stats;

public enum RunModeFilter
{
    All = 0,
    Solo = 1,
    Coop = 2,
}

public enum OutcomeFilter
{
    All = 0,
    Victory = 1,
    Defeat = 2,
}

public enum CardSortMode
{
    PickRateDesc = 0,
    PickRateAsc = 1,
    OfferedDesc = 2,
}

public sealed class AnalyticsFilter
{
    public RunModeFilter Mode { get; set; } = RunModeFilter.All;
    public OutcomeFilter Outcome { get; set; } = OutcomeFilter.All;
    public bool VanillaOnly { get; set; } = false;
    public string Character { get; set; } = "ALL";
    public CardSortMode CardSort { get; set; } = CardSortMode.PickRateDesc;
}

public sealed class DeckCardEntry
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("upgraded")] public bool Upgraded { get; set; }
    [JsonPropertyName("damage_dealt")] public int DamageDealt { get; set; }
}

public sealed class CardChoiceRecord
{
    [JsonPropertyName("card_id")] public string CardId { get; set; } = "";
    [JsonPropertyName("upgraded")] public bool Upgraded { get; set; }
    [JsonPropertyName("was_picked")] public bool WasPicked { get; set; }
    [JsonPropertyName("floor")] public int Floor { get; set; }
}

public sealed class RestChoiceRecord
{
    [JsonPropertyName("option_id")] public string OptionId { get; set; } = "";
    [JsonPropertyName("floor")] public int Floor { get; set; }
    [JsonPropertyName("hp")] public int Hp { get; set; }
    [JsonPropertyName("max_hp")] public int MaxHp { get; set; }
}

public sealed class ShopBuyRecord
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = ""; // Card / Relic / Potion / Removal
    [JsonPropertyName("item_id")] public string ItemId { get; set; } = "";
    [JsonPropertyName("floor")] public int Floor { get; set; }
}

public sealed class PlayerRunStats
{
    [JsonPropertyName("seat")] public int Seat { get; set; }
    [JsonPropertyName("player_id")] public ulong PlayerId { get; set; }
    [JsonPropertyName("player_name")] public string PlayerName { get; set; } = "";
    [JsonPropertyName("is_me")] public bool IsMe { get; set; }
    [JsonPropertyName("character")] public string Character { get; set; } = "";

    // Damage & Offense
    [JsonPropertyName("total_damage")] public int TotalDamage { get; set; }
    [JsonPropertyName("overkill_damage")] public int OverkillDamage { get; set; }
    [JsonPropertyName("block_broken_damage")] public int BlockBrokenDamage { get; set; }
    [JsonPropertyName("kills")] public int Kills { get; set; }
    [JsonPropertyName("max_turn_damage")] public int MaxTurnDamage { get; set; }
    [JsonPropertyName("damage_by_source")] public Dictionary<string, int> DamageBySource { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Block, Defense & Support
    [JsonPropertyName("block_generated")] public int BlockGenerated { get; set; }
    [JsonPropertyName("block_given_to_teammates")] public int BlockGivenToTeammates { get; set; }
    [JsonPropertyName("damage_blocked")] public int DamageBlocked { get; set; }
    [JsonPropertyName("damage_taken")] public int DamageTaken { get; set; }
    [JsonPropertyName("hp_healed")] public int HpHealed { get; set; }
    [JsonPropertyName("deaths")] public int Deaths { get; set; }
    [JsonPropertyName("near_deaths")] public int NearDeaths { get; set; }

    // Cards, Energy & Debuffs
    [JsonPropertyName("cards_played")] public int CardsPlayed { get; set; }
    [JsonPropertyName("attacks_played")] public int AttacksPlayed { get; set; }
    [JsonPropertyName("skills_played")] public int SkillsPlayed { get; set; }
    [JsonPropertyName("powers_played")] public int PowersPlayed { get; set; }
    [JsonPropertyName("energy_spent")] public int EnergySpent { get; set; }
    [JsonPropertyName("potions_used")] public int PotionsUsed { get; set; }
    [JsonPropertyName("debuffs_applied")] public int DebuffsApplied { get; set; }
    [JsonPropertyName("buffs_given_to_teammates")] public int BuffsGivenToTeammates { get; set; }

    // Economy & Loadout
    [JsonPropertyName("gold_gained")] public int GoldGained { get; set; }
    [JsonPropertyName("gold_spent")] public int GoldSpent { get; set; }
    [JsonPropertyName("final_hp")] public int FinalHp { get; set; }
    [JsonPropertyName("final_max_hp")] public int FinalMaxHp { get; set; }
    [JsonPropertyName("deck")] public List<DeckCardEntry> Deck { get; set; } = new();
    [JsonPropertyName("relics")] public List<string> Relics { get; set; } = new();
    [JsonPropertyName("potions")] public List<string> Potions { get; set; } = new();
}

public sealed class FightRecord
{
    [JsonPropertyName("floor")] public int Floor { get; set; }
    [JsonPropertyName("act")] public int Act { get; set; }
    [JsonPropertyName("room_type")] public string RoomType { get; set; } = "";
    [JsonPropertyName("encounter")] public string Encounter { get; set; } = "";
    [JsonPropertyName("turns")] public int Turns { get; set; }
    [JsonPropertyName("damage_by_player")] public Dictionary<int, int> DamageByPlayer { get; set; } = new();
    [JsonPropertyName("damage_taken_by_player")] public Dictionary<int, int> DamageTakenByPlayer { get; set; } = new();
    [JsonPropertyName("block_by_player")] public Dictionary<int, int> BlockByPlayer { get; set; } = new();
}

public sealed class AwardRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title_zh")] public string TitleZh { get; set; } = "";
    [JsonPropertyName("title_en")] public string TitleEn { get; set; } = "";
    [JsonPropertyName("winner_name")] public string WinnerName { get; set; } = "";
    [JsonPropertyName("winner_character")] public string WinnerCharacter { get; set; } = "";
    [JsonPropertyName("value_text")] public string ValueText { get; set; } = "";
    [JsonPropertyName("value_text_en")] public string ValueTextEn { get; set; } = "";
}

public sealed class WhoCarriedSummary
{
    [JsonPropertyName("run_id")] public string RunId { get; set; } = "";
    [JsonPropertyName("source_tag")] public string SourceTag { get; set; } = "recorded"; // recorded | native_history
    [JsonPropertyName("seed")] public string Seed { get; set; } = "";
    [JsonPropertyName("start_time_unix")] public long StartTimeUnix { get; set; }
    [JsonPropertyName("started_at")] public string StartedAt { get; set; } = "";
    [JsonPropertyName("duration_sec")] public double DurationSec { get; set; }
    [JsonPropertyName("game_version")] public string GameVersion { get; set; } = "";
    [JsonPropertyName("ascension")] public int Ascension { get; set; }
    [JsonPropertyName("game_mode")] public string GameMode { get; set; } = "Standard";
    [JsonPropertyName("outcome")] public string Outcome { get; set; } = "IN_PROGRESS"; // VICTORY | DEFEAT | ABANDONED | SAVED_OR_EXITED | IN_PROGRESS
    [JsonPropertyName("floor")] public int Floor { get; set; }
    [JsonPropertyName("act")] public int Act { get; set; } = 1;
    [JsonPropertyName("killed_by")] public string KilledBy { get; set; } = "";
    [JsonPropertyName("is_multiplayer")] public bool IsMultiplayer { get; set; }
    [JsonPropertyName("has_modded_content")] public bool HasModdedContent { get; set; }
    [JsonPropertyName("has_combat_stats")] public bool HasCombatStats { get; set; }
    [JsonPropertyName("players")] public List<PlayerRunStats> Players { get; set; } = new();
    [JsonPropertyName("awards")] public List<AwardRecord> Awards { get; set; } = new();
    [JsonPropertyName("fights")] public List<FightRecord> Fights { get; set; } = new();

    // Local player's macro decision history for style analytics
    [JsonPropertyName("local_card_choices")] public List<CardChoiceRecord> LocalCardChoices { get; set; } = new();
    [JsonPropertyName("local_rest_choices")] public List<RestChoiceRecord> LocalRestChoices { get; set; } = new();
    [JsonPropertyName("local_map_rooms")] public Dictionary<string, int> LocalMapRooms { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("local_shop_buys")] public List<ShopBuyRecord> LocalShopBuys { get; set; } = new();
    [JsonPropertyName("local_upgraded_cards")] public List<string> LocalUpgradedCards { get; set; } = new();
    [JsonPropertyName("local_removed_cards")] public List<string> LocalRemovedCards { get; set; } = new();

    public PlayerRunStats? GetLocalPlayer()
    {
        for (int i = 0; i < Players.Count; i++)
        {
            if (Players[i].IsMe)
            {
                return Players[i];
            }
        }
        return Players.Count > 0 ? Players[0] : null;
    }

    public int TotalTeamDamage()
    {
        int sum = 0;
        for (int i = 0; i < Players.Count; i++)
        {
            sum += Players[i].TotalDamage;
        }
        return sum;
    }

    public PlayerRunStats? GetMvpPlayer()
    {
        PlayerRunStats? best = null;
        for (int i = 0; i < Players.Count; i++)
        {
            if (best == null || Players[i].TotalDamage > best.TotalDamage)
            {
                best = Players[i];
            }
        }
        return best;
    }
}

public sealed class CardStatRow
{
    public string CardId { get; set; } = "";
    public int Offered { get; set; }
    public int Picked { get; set; }
    public double PickRate => Offered > 0 ? (double)Picked / Offered : 0.0;
}

public sealed class CharacterStatRow
{
    public string Character { get; set; } = "";
    public int Total { get; set; }
    public int Finished { get; set; }
    public int Wins { get; set; }
    public double AvgFloor { get; set; }
    public double WinRate => Finished > 0 ? (double)Wins / Finished : 0.0;
}

public sealed class AscensionStatRow
{
    public int Ascension { get; set; }
    public int Finished { get; set; }
    public int Wins { get; set; }
    public double WinRate => Finished > 0 ? (double)Wins / Finished : 0.0;
}

public sealed class TeammateStatRow
{
    public string PlayerName { get; set; } = "";
    public ulong PlayerId { get; set; }
    public int Runs { get; set; }
    public int Finished { get; set; }
    public int Wins { get; set; }
    public int Carries { get; set; }
    public double WinRate => Finished > 0 ? (double)Wins / Finished : 0.0;
}

public sealed class NameCountRow
{
    public string Name { get; set; } = "";
    public int Count { get; set; }
}

public sealed class AggregatedReport
{
    public int TotalLoadedRuns { get; set; }
    public int FilteredRunsCount { get; set; }
    public int FinishedRuns { get; set; }
    public int Wins { get; set; }
    public int SoloFinished { get; set; }
    public int SoloWins { get; set; }
    public int CoopFinished { get; set; }
    public int CoopWins { get; set; }
    public double AvgFloor { get; set; }
    public double AvgDeckSize { get; set; }

    public int CardChoiceEvents { get; set; }
    public int CardSkippedEvents { get; set; }
    public int RestSmithCount { get; set; }
    public int RestHealCount { get; set; }
    public int RestOtherCount { get; set; }
    public double AvgHealHpPct { get; set; }

    public long TotalAttacksPlayed { get; set; }
    public long TotalSkillsPlayed { get; set; }
    public long TotalPowersPlayed { get; set; }
    public long TotalCardsPlayed { get; set; }
    public int CombatStatsRunCount { get; set; }

    public List<string> AvailableCharacters { get; set; } = new();
    public List<CharacterStatRow> CharacterStats { get; set; } = new();
    public List<AscensionStatRow> AscensionStats { get; set; } = new();
    public List<TeammateStatRow> TeammateStats { get; set; } = new();
    public List<CardStatRow> CardStats { get; set; } = new();
    public List<NameCountRow> TopUpgradedCards { get; set; } = new();
    public List<NameCountRow> TopRemovedCards { get; set; } = new();
    public List<NameCountRow> MapRoomCounts { get; set; } = new();
    public List<NameCountRow> ShopBuyCounts { get; set; } = new();
    public List<NameCountRow> TopDamageCards { get; set; } = new();
    public List<WhoCarriedSummary> Runs { get; set; } = new();
}
