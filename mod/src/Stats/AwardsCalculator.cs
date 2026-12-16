using System;
using System.Collections.Generic;
using System.Linq;

namespace SpireStyleRecorder.Stats;

public static class AwardsCalculator
{
    public static List<AwardRecord> ComputeAwards(IReadOnlyList<PlayerRunStats> players, bool isMultiplayer)
    {
        List<AwardRecord> awards = new List<AwardRecord>();
        if (players.Count == 0)
        {
            return awards;
        }

        int totalTeamDamage = players.Sum(p => p.TotalDamage);

        // 1. The Carry (highest damage)
        PlayerRunStats? topDmg = BestBy(players, p => p.TotalDamage, minThreshold: 1);
        if (topDmg != null)
        {
            double pct = totalTeamDamage > 0 ? (100.0 * topDmg.TotalDamage / totalTeamDamage) : 100.0;
            awards.Add(Make(
                "the_carry",
                "全场凯瑞",
                "The Carry",
                topDmg,
                isMultiplayer ? $"{topDmg.TotalDamage:N0} 伤害 ({pct:0.0}%)" : $"{topDmg.TotalDamage:N0} 伤害",
                isMultiplayer ? $"{topDmg.TotalDamage:N0} dmg ({pct:0.0}%)" : $"{topDmg.TotalDamage:N0} dmg"));
        }

        // 2. The Wall (highest block generated)
        PlayerRunStats? topBlock = BestBy(players, p => p.BlockGenerated, minThreshold: 1);
        if (topBlock != null)
        {
            awards.Add(Make("the_wall", "铜墙铁壁", "The Wall", topBlock, $"{topBlock.BlockGenerated:N0} 格挡", $"{topBlock.BlockGenerated:N0} block"));
        }

        // 3. Protector (support block/buffs given to teammates, co-op only)
        if (isMultiplayer)
        {
            PlayerRunStats? protector = BestBy(
                players,
                p => p.BlockGivenToTeammates + p.BuffsGivenToTeammates * 5,
                minThreshold: 1);
            if (protector != null)
            {
                string val = protector.BlockGivenToTeammates > 0 && protector.BuffsGivenToTeammates > 0
                    ? $"盾{protector.BlockGivenToTeammates} / 增益{protector.BuffsGivenToTeammates}"
                    : protector.BlockGivenToTeammates > 0
                        ? $"给队友 {protector.BlockGivenToTeammates} 格挡"
                        : $"给队友 {protector.BuffsGivenToTeammates} 增益";
                string valEn = protector.BlockGivenToTeammates > 0 && protector.BuffsGivenToTeammates > 0
                    ? $"{protector.BlockGivenToTeammates} blk / {protector.BuffsGivenToTeammates} buffs"
                    : protector.BlockGivenToTeammates > 0
                        ? $"{protector.BlockGivenToTeammates} block given"
                        : $"{protector.BuffsGivenToTeammates} buffs given";
                awards.Add(Make("protector", "护盾天使", "Protector", protector, val, valEn));
            }
        }

        // 4. Siege Breaker (highest enemy block knocked off)
        PlayerRunStats? breaker = BestBy(players, p => p.BlockBrokenDamage, minThreshold: 1);
        if (breaker != null)
        {
            awards.Add(Make("siege_breaker", "破甲先锋", "Siege Breaker", breaker, $"破盾 {breaker.BlockBrokenDamage:N0}", $"{breaker.BlockBrokenDamage:N0} block broken"));
        }

        // 5. Executioner (most kills)
        PlayerRunStats? exec = BestBy(players, p => p.Kills, minThreshold: 1);
        if (exec != null)
        {
            awards.Add(Make("executioner", "收割之王", "Executioner", exec, $"{exec.Kills} 击杀", $"{exec.Kills} kills"));
        }

        // 6. Card Engine (most cards played)
        PlayerRunStats? cards = BestBy(players, p => p.CardsPlayed, minThreshold: 1);
        if (cards != null)
        {
            awards.Add(Make("card_engine", "永动机", "Card Engine", cards, $"出牌 {cards.CardsPlayed:N0} 张", $"{cards.CardsPlayed:N0} cards played"));
        }

        // 7. Debuff Master (most debuffs applied)
        PlayerRunStats? debuffer = BestBy(players, p => p.DebuffsApplied, minThreshold: 1);
        if (debuffer != null)
        {
            awards.Add(Make("debuff_master", "异常大师", "Debuff Master", debuffer, $"施加 {debuffer.DebuffsApplied:N0} 层负面", $"{debuffer.DebuffsApplied:N0} debuffs"));
        }

        // 8. Medic (most HP healed)
        PlayerRunStats? medic = BestBy(players, p => p.HpHealed, minThreshold: 1);
        if (medic != null)
        {
            awards.Add(Make("medic", "战地医生", "Medic", medic, $"治疗 {medic.HpHealed:N0} 生命", $"{medic.HpHealed:N0} HP healed"));
        }

        // 9. Burst King (highest single-turn damage)
        PlayerRunStats? burst = BestBy(players, p => p.MaxTurnDamage, minThreshold: 1);
        if (burst != null)
        {
            awards.Add(Make("burst_king", "单回合爆发", "Burst King", burst, $"单回合 {burst.MaxTurnDamage:N0} 伤害", $"{burst.MaxTurnDamage:N0} single-turn dmg"));
        }

        // 10. Unscathed (0 damage taken, or lowest damage taken among survivors in co-op)
        PlayerRunStats? unscathed = players.FirstOrDefault(p => p.DamageTaken == 0 && p.Deaths == 0 && p.TotalDamage > 0);
        if (unscathed != null)
        {
            awards.Add(Make("unscathed", "无伤大师", "Unscathed", unscathed, "全程 0 掉血", "0 damage taken"));
        }
        else if (isMultiplayer)
        {
            PlayerRunStats? survivor = players
                .Where(p => p.Deaths == 0)
                .OrderBy(p => p.DamageTaken)
                .FirstOrDefault();
            if (survivor != null)
            {
                awards.Add(Make("unscathed", "身法大师", "Untouchable", survivor, $"仅承伤 {survivor.DamageTaken:N0}", $"Only {survivor.DamageTaken:N0} dmg taken"));
            }
        }

        // 11. Punching Bag (highest damage taken)
        PlayerRunStats? tank = BestBy(players, p => p.DamageTaken, minThreshold: isMultiplayer ? 1 : 30);
        if (tank != null)
        {
            awards.Add(Make("punching_bag", "人形沙包", "Punching Bag", tank, $"承伤 {tank.DamageTaken:N0}", $"{tank.DamageTaken:N0} dmg taken"));
        }

        return awards;
    }

    private static PlayerRunStats? BestBy(
        IReadOnlyList<PlayerRunStats> players,
        Func<PlayerRunStats, int> selector,
        int minThreshold)
    {
        PlayerRunStats? best = null;
        int bestVal = minThreshold - 1;
        for (int i = 0; i < players.Count; i++)
        {
            int v = selector(players[i]);
            if (v > bestVal)
            {
                bestVal = v;
                best = players[i];
            }
        }
        return best;
    }

    private static AwardRecord Make(string id, string titleZh, string titleEn, PlayerRunStats winner, string valueText, string valueTextEn)
    {
        return new AwardRecord
        {
            Id = id,
            TitleZh = titleZh,
            TitleEn = titleEn,
            WinnerName = string.IsNullOrWhiteSpace(winner.PlayerName) ? winner.Character : winner.PlayerName,
            WinnerCharacter = winner.Character,
            ValueText = valueText,
            ValueTextEn = valueTextEn,
        };
    }
}
