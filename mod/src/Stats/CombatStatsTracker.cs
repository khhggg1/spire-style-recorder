using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Combat.History;
using MegaCrit.Sts2.Core.Combat.History.Entries;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using SpireAdvisor;
using SpireAdvisor.Decisions;
using SpireHost.Driver;
using SpireHost.Obs.Vocab;

namespace SpireStyleRecorder.Stats;

internal static class HealTracker
{
    private static CombatStatsTracker? _active;

    public static void Attach(CombatStatsTracker? tracker) => _active = tracker;

    public static void Install(Harmony h)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(
                typeof(CreatureCmd),
                nameof(CreatureCmd.Heal),
                new[] { typeof(Creature), typeof(decimal), typeof(bool) });
            if (target == null)
            {
                Log.Warn("HealTracker skipped: CreatureCmd.Heal(Creature, decimal, bool) not found");
                return;
            }
            h.Patch(
                target,
                postfix: new HarmonyMethod(typeof(HealTracker).GetMethod(nameof(HealPostfix), BindingFlags.NonPublic | BindingFlags.Static)));
        }
        catch (Exception e)
        {
            Log.Warn("HealTracker install failed: " + e.Message);
        }
    }

    private static void HealPostfix(Creature creature, decimal amount)
    {
        if (amount <= 0m || creature == null)
        {
            return;
        }
        _active?.RecordHeal(creature, (int)Math.Round(amount, MidpointRounding.AwayFromZero));
    }
}

internal sealed class CombatStatsTracker
{
    private RunState? _run;
    private string _runId = "";
    private string _gameVersion = "";
    private bool _hasModdedContent;
    private readonly List<PlayerRunStats> _players = new();
    private readonly Dictionary<Player, int> _seatByPlayer = new();
    private readonly Dictionary<int, bool> _wasAlive = new();

    private CombatState? _activeCombat;
    private FightRecord? _activeFight;
    private int _lastHistoryIndex;
    private int _currentRound = -1;
    private readonly Dictionary<int, int> _roundDamage = new();
    private readonly List<FightRecord> _fights = new();
    private List<PlayerRunStats>? _preCombatPlayers;
    private List<FightRecord>? _preCombatFights;

    public bool HasActiveRun => _run != null;

    public void Reset()
    {
        _run = null;
        _players.Clear();
        _seatByPlayer.Clear();
        _wasAlive.Clear();
        _activeCombat = null;
        _activeFight = null;
        _lastHistoryIndex = 0;
        _currentRound = -1;
        _roundDamage.Clear();
        _fights.Clear();
        _preCombatPlayers = null;
        _preCombatFights = null;
    }

    public void ResumeFromSummary(RunState run, WhoCarriedSummary prev, string runId, string gameVersion, VocabSet? vocab)
    {
        EnsureRun(run, runId, gameVersion, vocab);
        _hasModdedContent = _hasModdedContent || prev.HasModdedContent;

        for (int i = 0; i < _players.Count && i < prev.Players.Count; i++)
        {
            PlayerRunStats cur = _players[i];
            PlayerRunStats old = prev.Players[i];
            if (!string.Equals(cur.Character, old.Character, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            cur.TotalDamage = old.TotalDamage;
            cur.OverkillDamage = old.OverkillDamage;
            cur.BlockBrokenDamage = old.BlockBrokenDamage;
            cur.Kills = old.Kills;
            cur.MaxTurnDamage = old.MaxTurnDamage;
            cur.DamageBySource = new Dictionary<string, int>(old.DamageBySource, StringComparer.OrdinalIgnoreCase);
            cur.BlockGenerated = old.BlockGenerated;
            cur.BlockGivenToTeammates = old.BlockGivenToTeammates;
            cur.DamageBlocked = old.DamageBlocked;
            cur.DamageTaken = old.DamageTaken;
            cur.HpHealed = old.HpHealed;
            cur.Deaths = old.Deaths;
            cur.NearDeaths = old.NearDeaths;
            cur.CardsPlayed = old.CardsPlayed;
            cur.AttacksPlayed = old.AttacksPlayed;
            cur.SkillsPlayed = old.SkillsPlayed;
            cur.PowersPlayed = old.PowersPlayed;
            cur.EnergySpent = old.EnergySpent;
            cur.PotionsUsed = old.PotionsUsed;
            cur.DebuffsApplied = old.DebuffsApplied;
            cur.BuffsGivenToTeammates = old.BuffsGivenToTeammates;
        }

        _fights.Clear();
        foreach (FightRecord fr in prev.Fights)
        {
            if (fr.Floor < run.TotalFloor)
            {
                _fights.Add(CloneFight(fr));
            }
        }
        _preCombatPlayers = null;
        _preCombatFights = null;
    }

    public void EnsureRun(RunState run, string runId, string gameVersion, VocabSet? vocab)
    {
        if (ReferenceEquals(_run, run))
        {
            return;
        }
        Reset();
        _run = run;
        _runId = runId;
        _gameVersion = gameVersion;

        for (int i = 0; i < run.Players.Count; i++)
        {
            Player p = run.Players[i];
            bool isMe = false;
            try { isMe = LocalContext.IsMe(p); } catch { isMe = (i == 0); }

            string charId = Labels.NormalizeCharacterId(p.Character?.Id?.Entry);
            string name = ResolvePlayerName(run, p, i, isMe, charId);

            PlayerRunStats ps = new PlayerRunStats
            {
                Seat = i,
                PlayerId = p.NetId,
                PlayerName = name,
                IsMe = isMe,
                Character = charId,
                FinalHp = p.Creature.CurrentHp,
                FinalMaxHp = p.Creature.MaxHp,
            };
            _players.Add(ps);
            _seatByPlayer[p] = i;
            _wasAlive[i] = p.Creature.IsAlive;
        }

        if (!_players.Any(x => x.IsMe) && _players.Count > 0)
        {
            _players[0].IsMe = true;
        }
        _hasModdedContent = CheckModded(run, vocab);
    }

    private static string ResolvePlayerName(RunState run, Player p, int seat, bool isMe, string charId)
    {
        if (run.Players.Count <= 1)
        {
            return "我";
        }
        try
        {
            string? pname = PlatformUtil.GetPlayerName(PlatformUtil.PrimaryPlatform, p.NetId);
            if (!string.IsNullOrWhiteSpace(pname))
            {
                string trimmed = pname.Trim();
                if (!isMe || !ulong.TryParse(trimmed, out _))
                {
                    return trimmed;
                }
            }
        }
        catch { }
        return isMe ? "我" : Labels.CharacterName(charId) + (seat > 0 ? $" #{seat + 1}" : "");
    }

    public void Tick(RunState run, string runId, string gameVersion, VocabSet? vocab)
    {
        EnsureRun(run, runId, gameVersion, vocab);

        // Death transitions
        for (int i = 0; i < run.Players.Count && i < _players.Count; i++)
        {
            bool alive = run.Players[i].Creature.IsAlive;
            if (_wasAlive.TryGetValue(i, out bool prevAlive) && prevAlive && !alive)
            {
                _players[i].Deaths++;
            }
            _wasAlive[i] = alive;
            _players[i].FinalHp = run.Players[i].Creature.CurrentHp;
            _players[i].FinalMaxHp = run.Players[i].Creature.MaxHp;
        }

        bool inCombat = CombatManager.Instance.IsInProgress && run.CurrentRoom is CombatRoom;
        if (!inCombat || run.CurrentRoom is not CombatRoom cr || cr.CombatState == null)
        {
            if (_activeCombat != null)
            {
                DrainHistory(_activeCombat);
                _activeCombat = null;
                _activeFight = null;
                _lastHistoryIndex = 0;
                _currentRound = -1;
                _roundDamage.Clear();
                _preCombatPlayers = null;
                _preCombatFights = null;
            }
            return;
        }

        CombatState cs = cr.CombatState;
        if (!ReferenceEquals(_activeCombat, cs))
        {
            _preCombatPlayers = _players.Select(ClonePlayerStats).ToList();
            _preCombatFights = _fights.Select(CloneFight).ToList();
            _activeCombat = cs;
            _lastHistoryIndex = 0;
            _currentRound = cs.RoundNumber;
            _roundDamage.Clear();

            string enc = "";
            try { enc = AnalyticsAggregator.NormalizeModelId(cr.Encounter?.Id?.Entry); } catch { }
            _activeFight = new FightRecord
            {
                Floor = run.TotalFloor,
                Act = run.CurrentActIndex + 1,
                RoomType = run.CurrentRoom.RoomType.ToString(),
                Encounter = enc,
                Turns = Math.Max(1, cs.RoundNumber),
            };
            _fights.Add(_activeFight);
        }

        if (_activeFight != null)
        {
            _activeFight.Turns = Math.Max(_activeFight.Turns, cs.RoundNumber);
        }
        DrainHistory(cs);
    }

    private void DrainHistory(CombatState cs)
    {
        List<CombatHistoryEntry> entries = CombatManager.Instance.History._entries;
        if (_lastHistoryIndex > entries.Count)
        {
            _lastHistoryIndex = 0;
        }
        while (_lastHistoryIndex < entries.Count)
        {
            CombatHistoryEntry entry = entries[_lastHistoryIndex++];
            ProcessEntry(entry);
        }
    }

    private void ProcessEntry(CombatHistoryEntry entry)
    {
        if (entry.RoundNumber != _currentRound)
        {
            _currentRound = entry.RoundNumber;
            _roundDamage.Clear();
        }

        switch (entry)
        {
            case DamageReceivedEntry de:
            {
                int recvSeat = SeatOf(de.Receiver);
                int dealSeat = SeatOf(de.Dealer);

                // Player taking damage or blocking enemy hit
                if (recvSeat >= 0)
                {
                    PlayerRunStats ps = _players[recvSeat];
                    int unblocked = Math.Max(0, de.Result.UnblockedDamage);
                    int blocked = Math.Max(0, de.Result.BlockedDamage);
                    ps.DamageBlocked += blocked;
                    if (unblocked > 0)
                    {
                        ps.DamageTaken += unblocked;
                        if (_activeFight != null)
                        {
                            _activeFight.DamageTakenByPlayer[recvSeat] =
                                _activeFight.DamageTakenByPlayer.TryGetValue(recvSeat, out int dt) ? dt + unblocked : unblocked;
                        }
                        if (de.Receiver.IsAlive && de.Receiver.CurrentHp > 0 && de.Receiver.CurrentHp <= 5)
                        {
                            ps.NearDeaths++;
                        }
                    }
                }

                // Player (or pet) dealing damage to an enemy
                if (dealSeat >= 0 && de.Receiver != null && de.Receiver.IsEnemy)
                {
                    PlayerRunStats ps = _players[dealSeat];
                    int hpDmg = Math.Max(0, de.Result.UnblockedDamage);
                    int blkDmg = Math.Max(0, de.Result.BlockedDamage);
                    int total = hpDmg + blkDmg;
                    if (total > 0)
                    {
                        ps.TotalDamage += total;
                        ps.BlockBrokenDamage += blkDmg;
                        ps.OverkillDamage += Math.Max(0, de.Result.OverkillDamage);

                        int rDmg = (_roundDamage.TryGetValue(dealSeat, out int prev) ? prev : 0) + total;
                        _roundDamage[dealSeat] = rDmg;
                        if (rDmg > ps.MaxTurnDamage)
                        {
                            ps.MaxTurnDamage = rDmg;
                        }

                        if (_activeFight != null)
                        {
                            _activeFight.DamageByPlayer[dealSeat] =
                                _activeFight.DamageByPlayer.TryGetValue(dealSeat, out int fd) ? fd + total : total;
                        }

                        string srcKey = de.CardSource != null
                            ? de.CardSource.Id.Entry
                            : (de.Dealer != null && de.Dealer.IsPet ? "PET" : "RELIC_OR_POWER");
                        ps.DamageBySource[srcKey] = ps.DamageBySource.TryGetValue(srcKey, out int sd) ? sd + total : total;
                    }
                    if (de.Result.WasTargetKilled)
                    {
                        ps.Kills++;
                    }
                }
                break;
            }
            case BlockGainedEntry be:
            {
                int amount = (int)Math.Round(Convert.ToDecimal(be.Amount), MidpointRounding.AwayFromZero);
                if (amount <= 0)
                {
                    break;
                }
                int recvSeat = SeatOf(be.Receiver);
                int giverSeat = be.CardPlay?.Player != null ? SeatOfPlayer(be.CardPlay.Player) : SeatOf(be.Actor);
                if (giverSeat >= 0)
                {
                    PlayerRunStats giver = _players[giverSeat];
                    giver.BlockGenerated += amount;
                    if (recvSeat >= 0 && recvSeat != giverSeat)
                    {
                        giver.BlockGivenToTeammates += amount;
                    }
                    if (_activeFight != null)
                    {
                        _activeFight.BlockByPlayer[giverSeat] =
                            _activeFight.BlockByPlayer.TryGetValue(giverSeat, out int fb) ? fb + amount : amount;
                    }
                }
                else if (recvSeat >= 0)
                {
                    _players[recvSeat].BlockGenerated += amount;
                    if (_activeFight != null)
                    {
                        _activeFight.BlockByPlayer[recvSeat] =
                            _activeFight.BlockByPlayer.TryGetValue(recvSeat, out int fb) ? fb + amount : amount;
                    }
                }
                break;
            }
            case CardPlayFinishedEntry ce:
            {
                if (!ce.CardPlay.IsFirstInSeries)
                {
                    break;
                }
                int s = SeatOfPlayer(ce.CardPlay.Player);
                if (s >= 0)
                {
                    PlayerRunStats ps = _players[s];
                    ps.CardsPlayed++;
                    switch (ce.CardPlay.Card.Type)
                    {
                        case CardType.Attack: ps.AttacksPlayed++; break;
                        case CardType.Skill: ps.SkillsPlayed++; break;
                        case CardType.Power: ps.PowersPlayed++; break;
                    }
                }
                break;
            }
            case EnergySpentEntry ee:
            {
                int s = SeatOf(ee.Actor);
                if (s >= 0 && ee.Amount > 0)
                {
                    _players[s].EnergySpent += ee.Amount;
                }
                break;
            }
            case PotionUsedEntry pe:
            {
                int s = SeatOf(pe.Actor);
                if (s >= 0)
                {
                    _players[s].PotionsUsed++;
                }
                break;
            }
            case PowerReceivedEntry pr:
            {
                if (pr.Power == null)
                {
                    break;
                }
                int applierSeat = SeatOf(pr.Applier ?? pr.Actor);
                if (applierSeat < 0)
                {
                    break;
                }
                int amt = Math.Max(1, Math.Abs((int)Math.Round(Convert.ToDecimal(pr.Amount), MidpointRounding.AwayFromZero)));
                if (pr.Power.Type == PowerType.Debuff && pr.Actor != null && pr.Actor.IsEnemy)
                {
                    _players[applierSeat].DebuffsApplied += amt;
                }
                else if (pr.Power.Type == PowerType.Buff && pr.Actor != null)
                {
                    int recvSeat = SeatOf(pr.Actor);
                    if (recvSeat >= 0 && recvSeat != applierSeat)
                    {
                        _players[applierSeat].BuffsGivenToTeammates++;
                    }
                }
                break;
            }
        }
    }

    public void RecordHeal(Creature creature, int amount)
    {
        if (amount <= 0)
        {
            return;
        }
        int s = SeatOf(creature);
        if (s >= 0)
        {
            _players[s].HpHealed += amount;
        }
    }

    private int SeatOf(Creature? c)
    {
        if (c == null)
        {
            return -1;
        }
        if (c.Player != null && _seatByPlayer.TryGetValue(c.Player, out int s))
        {
            return s;
        }
        if (c.IsPet && c.PetOwner != null && _seatByPlayer.TryGetValue(c.PetOwner, out int ps))
        {
            return ps;
        }
        return -1;
    }

    private int SeatOfPlayer(Player? p)
    {
        return p != null && _seatByPlayer.TryGetValue(p, out int s) ? s : -1;
    }

    private static bool CheckModded(RunState run, VocabSet? vocab)
    {
        if (vocab == null)
        {
            return false;
        }
        try
        {
            foreach (Player p in run.Players)
            {
                string ch = Labels.NormalizeCharacterId(p.Character?.Id?.Entry);
                if (vocab.Has("character") && !vocab["character"].Index.ContainsKey(ch))
                {
                    return true;
                }
                if (vocab.Has("card"))
                {
                    foreach (CardModel c in p.Deck.Cards)
                    {
                        if (!vocab["card"].Index.ContainsKey(c.Id.Entry))
                        {
                            return true;
                        }
                    }
                }
                if (vocab.Has("relic"))
                {
                    foreach (RelicModel r in p.Relics)
                    {
                        if (!vocab["relic"].Index.ContainsKey(r.Id.Entry))
                        {
                            return true;
                        }
                    }
                }
            }
        }
        catch { }
        return false;
    }

    public WhoCarriedSummary BuildSummary(RunState run, string outcome, DateTimeOffset startedAt, VocabSet? vocab)
    {
        EnsureRun(run, _runId, _gameVersion, vocab);
        bool rollbackMidCombat = outcome == "SAVED_OR_EXITED" && _activeCombat != null && _preCombatPlayers != null;
        if (!rollbackMidCombat && _activeCombat != null)
        {
            DrainHistory(_activeCombat);
        }

        List<PlayerRunStats> sourcePlayers = rollbackMidCombat ? _preCombatPlayers! : _players;
        List<FightRecord> sourceFights = rollbackMidCombat && _preCombatFights != null ? _preCombatFights : _fights;
        List<PlayerRunStats> clonedPlayers = sourcePlayers.Select(ClonePlayerStats).ToList();

        // Sync decks, relics, potions, gold, HP
        for (int i = 0; i < run.Players.Count && i < clonedPlayers.Count; i++)
        {
            Player p = run.Players[i];
            PlayerRunStats ps = clonedPlayers[i];
            ps.FinalHp = p.Creature.CurrentHp;
            ps.FinalMaxHp = p.Creature.MaxHp;
            ps.Deck.Clear();
            try
            {
                foreach (CardModel c in p.Deck.Cards)
                {
                    ps.DamageBySource.TryGetValue(c.Id.Entry, out int dmg);
                    ps.Deck.Add(new DeckCardEntry
                    {
                        Id = c.Id.Entry,
                        Upgraded = c.IsUpgraded,
                        DamageDealt = dmg,
                    });
                }
            }
            catch { }

            ps.Relics.Clear();
            try
            {
                foreach (RelicModel r in p.Relics)
                {
                    ps.Relics.Add(r.Id.Entry);
                }
            }
            catch { }

            ps.Potions.Clear();
            try
            {
                foreach (PotionModel? pot in p.PotionSlots)
                {
                    if (pot != null)
                    {
                        ps.Potions.Add(pot.Id.Entry);
                    }
                }
            }
            catch { }
        }

        string killedBy = "";
        if (string.Equals(outcome, "DEFEAT", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                RunHistory? hist = (NOverlayStack.Instance?.Peek() as NGameOverScreen)?._history ?? RunManager.Instance?.History;
                string enc = AnalyticsAggregator.NormalizeModelId(hist?.KilledByEncounter?.Entry);
                string evt = AnalyticsAggregator.NormalizeModelId(hist?.KilledByEvent?.Entry);
                if (!string.IsNullOrEmpty(enc) && !string.Equals(enc, "NONE", StringComparison.OrdinalIgnoreCase))
                {
                    killedBy = enc;
                }
                else if (!string.IsNullOrEmpty(evt) && !string.Equals(evt, "NONE", StringComparison.OrdinalIgnoreCase))
                {
                    killedBy = evt;
                }
            }
            catch { }
        }

        WhoCarriedSummary summary = new WhoCarriedSummary
        {
            RunId = _runId,
            SourceTag = "recorded",
            Seed = GameSnapshot.GetRunSeed(run),
            StartedAt = startedAt.ToString("o"),
            StartTimeUnix = startedAt.ToUnixTimeSeconds(),
            DurationSec = Math.Round((DateTimeOffset.Now - startedAt).TotalSeconds, 1),
            GameVersion = _gameVersion,
            Ascension = run.AscensionLevel,
            GameMode = run.GameMode.ToString(),
            Outcome = outcome,
            Floor = run.TotalFloor,
            Act = run.CurrentActIndex + 1,
            KilledBy = killedBy,
            IsMultiplayer = run.Players.Count > 1,
            HasModdedContent = _hasModdedContent || CheckModded(run, vocab),
            HasCombatStats = true,
            Players = clonedPlayers,
            Fights = sourceFights.Select(CloneFight).ToList(),
        };

        // Extract macro choices & gold from MapPointHistory
        ExtractMapPointHistory(run, summary);
        summary.Awards = AwardsCalculator.ComputeAwards(summary.Players, summary.IsMultiplayer);
        return summary;
    }

    private static void ExtractMapPointHistory(RunState run, WhoCarriedSummary summary)
    {
        try
        {
            int floor = 0;
            Dictionary<ulong, PlayerRunStats> byPid = new();
            foreach (PlayerRunStats ps in summary.Players)
            {
                ps.GoldGained = 0;
                ps.GoldSpent = 0;
                if (ps.PlayerId != 0 && !byPid.ContainsKey(ps.PlayerId))
                {
                    byPid[ps.PlayerId] = ps;
                }
            }

            foreach (IReadOnlyList<MapPointHistoryEntry> act in run.MapPointHistory)
            {
                foreach (MapPointHistoryEntry entry in act)
                {
                    floor++;
                    string mpt = entry.MapPointType.ToString();
                    if (!string.IsNullOrEmpty(mpt) && !string.Equals(mpt, "Ancient", StringComparison.OrdinalIgnoreCase))
                    {
                        summary.LocalMapRooms[mpt] = summary.LocalMapRooms.TryGetValue(mpt, out int cnt) ? cnt + 1 : 1;
                    }

                    if (entry.PlayerStats == null)
                    {
                        continue;
                    }
                    for (int idx = 0; idx < entry.PlayerStats.Count; idx++)
                    {
                        PlayerMapPointHistoryEntry pStat = entry.PlayerStats[idx];
                        PlayerRunStats? ps = (pStat.PlayerId != 0 && byPid.TryGetValue(pStat.PlayerId, out var found))
                            ? found
                            : (idx < summary.Players.Count ? summary.Players[idx] : null);
                        if (ps == null)
                        {
                            continue;
                        }
                        ps.GoldGained += pStat.GoldGained;
                        ps.GoldSpent += pStat.GoldSpent;

                        if (!ps.IsMe)
                        {
                            continue;
                        }
                        if (pStat.CardChoices != null)
                        {
                            foreach (var cc in pStat.CardChoices)
                            {
                                string cid = cc.Card?.Id?.Entry ?? "";
                                if (!string.IsNullOrEmpty(cid))
                                {
                                    summary.LocalCardChoices.Add(new CardChoiceRecord
                                    {
                                        CardId = cid,
                                        Upgraded = (cc.Card?.CurrentUpgradeLevel ?? 0) > 0,
                                        WasPicked = cc.wasPicked,
                                        Floor = floor,
                                    });
                                }
                            }
                        }
                        if (pStat.RestSiteChoices != null)
                        {
                            foreach (var rc in pStat.RestSiteChoices)
                            {
                                string opt = rc?.ToString() ?? "";
                                if (!string.IsNullOrEmpty(opt))
                                {
                                    summary.LocalRestChoices.Add(new RestChoiceRecord
                                    {
                                        OptionId = opt.ToUpperInvariant(),
                                        Floor = floor,
                                        Hp = pStat.CurrentHp,
                                        MaxHp = pStat.MaxHp,
                                    });
                                }
                            }
                        }
                        if (pStat.UpgradedCards != null)
                        {
                            foreach (var uc in pStat.UpgradedCards)
                            {
                                string uid = AnalyticsAggregator.NormalizeModelId(uc?.ToString());
                                if (!string.IsNullOrEmpty(uid))
                                {
                                    summary.LocalUpgradedCards.Add(uid);
                                }
                            }
                        }
                        if (pStat.CardsRemoved != null)
                        {
                            foreach (var rmc in pStat.CardsRemoved)
                            {
                                string rmid = rmc?.Id?.Entry ?? "";
                                if (!string.IsNullOrEmpty(rmid))
                                {
                                    summary.LocalRemovedCards.Add(rmid);
                                }
                            }
                        }
                        if (pStat.BoughtRelics != null)
                        {
                            foreach (var br in pStat.BoughtRelics)
                            {
                                summary.LocalShopBuys.Add(new ShopBuyRecord
                                {
                                    Kind = "Relic",
                                    ItemId = AnalyticsAggregator.NormalizeModelId(br?.ToString()),
                                    Floor = floor,
                                });
                            }
                        }
                        if (pStat.BoughtPotions != null)
                        {
                            foreach (var bp in pStat.BoughtPotions)
                            {
                                summary.LocalShopBuys.Add(new ShopBuyRecord
                                {
                                    Kind = "Potion",
                                    ItemId = AnalyticsAggregator.NormalizeModelId(bp?.ToString()),
                                    Floor = floor,
                                });
                            }
                        }
                        if (pStat.BoughtColorless != null)
                        {
                            foreach (var bc in pStat.BoughtColorless)
                            {
                                summary.LocalShopBuys.Add(new ShopBuyRecord
                                {
                                    Kind = "Card",
                                    ItemId = AnalyticsAggregator.NormalizeModelId(bc?.ToString()),
                                    Floor = floor,
                                });
                            }
                        }
                    }
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn("ExtractMapPointHistory partial skip: " + e.Message);
        }
    }

    private static FightRecord CloneFight(FightRecord src)
    {
        return new FightRecord
        {
            Floor = src.Floor,
            Act = src.Act,
            RoomType = src.RoomType,
            Encounter = src.Encounter,
            Turns = src.Turns,
            DamageByPlayer = new Dictionary<int, int>(src.DamageByPlayer),
            DamageTakenByPlayer = new Dictionary<int, int>(src.DamageTakenByPlayer),
        };
    }

    private static PlayerRunStats ClonePlayerStats(PlayerRunStats src)
    {
        return new PlayerRunStats
        {
            Seat = src.Seat,
            PlayerId = src.PlayerId,
            PlayerName = src.PlayerName,
            IsMe = src.IsMe,
            Character = src.Character,
            TotalDamage = src.TotalDamage,
            OverkillDamage = src.OverkillDamage,
            BlockBrokenDamage = src.BlockBrokenDamage,
            Kills = src.Kills,
            MaxTurnDamage = src.MaxTurnDamage,
            DamageBySource = new Dictionary<string, int>(src.DamageBySource, StringComparer.OrdinalIgnoreCase),
            BlockGenerated = src.BlockGenerated,
            BlockGivenToTeammates = src.BlockGivenToTeammates,
            DamageBlocked = src.DamageBlocked,
            DamageTaken = src.DamageTaken,
            HpHealed = src.HpHealed,
            Deaths = src.Deaths,
            NearDeaths = src.NearDeaths,
            CardsPlayed = src.CardsPlayed,
            AttacksPlayed = src.AttacksPlayed,
            SkillsPlayed = src.SkillsPlayed,
            PowersPlayed = src.PowersPlayed,
            EnergySpent = src.EnergySpent,
            PotionsUsed = src.PotionsUsed,
            DebuffsApplied = src.DebuffsApplied,
            BuffsGivenToTeammates = src.BuffsGivenToTeammates,
            GoldGained = src.GoldGained,
            GoldSpent = src.GoldSpent,
            FinalHp = src.FinalHp,
            FinalMaxHp = src.FinalMaxHp,
            Deck = new List<DeckCardEntry>(src.Deck),
            Relics = new List<string>(src.Relics),
            Potions = new List<string>(src.Potions),
        };
    }
}
