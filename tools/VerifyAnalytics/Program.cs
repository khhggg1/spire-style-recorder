using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SpireStyleRecorder.Stats;

string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
string stsDir = Path.Combine(appData, "SlayTheSpire2");
string styleDir = Path.Combine(localAppData, "SpireStyle");
string vocabJson = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "spire-advisor", "vocab", "vocab.json"));
if (!File.Exists(vocabJson))
{
    vocabJson = @"d:\work6\gemini\spire-advisor\vocab\vocab.json";
}

// 1. Test AwardsCalculator on synthetic 3-player co-op team
var team = new List<PlayerRunStats>
{
    new() { Seat = 0, IsMe = true, PlayerName = "Alice", Character = "SILENT", TotalDamage = 1800, DebuffsApplied = 42, CardsPlayed = 210, MaxTurnDamage = 95, DamageTaken = 34 },
    new() { Seat = 1, IsMe = false, PlayerName = "Bob", Character = "IRONCLAD", TotalDamage = 1200, BlockGenerated = 900, BlockGivenToTeammates = 180, BlockBrokenDamage = 240, Kills = 14, DamageTaken = 65 },
    new() { Seat = 2, IsMe = false, PlayerName = "Carol", Character = "DEFECT", TotalDamage = 950, HpHealed = 45, DamageTaken = 0 },
};
var awards = AwardsCalculator.ComputeAwards(team, isMultiplayer: true);
if (!awards.Any(a => a.Id == "the_carry" && a.WinnerName == "Alice"))
    throw new Exception("Expected Alice as the_carry");
if (!awards.Any(a => a.Id == "protector" && a.WinnerName == "Bob"))
    throw new Exception("Expected Bob as protector");
if (!awards.Any(a => a.Id == "unscathed" && a.WinnerName == "Carol"))
    throw new Exception("Expected Carol as unscathed");
Console.WriteLine($"Test 1 OK: AwardsCalculator produced {awards.Count} co-op awards.");

// 2. Test AnalyticsAggregator on real user history (.run files) + VanillaOnly toggle
ulong steamId = ulong.TryParse(Environment.GetEnvironmentVariable("STS2_STEAM_ID"), out ulong sid) ? sid : 0UL;
var allRuns = AnalyticsAggregator.LoadAllRuns(styleDir, stsDir, vocabJson, localSteamId: steamId, includeNativeHistory: true);
Console.WriteLine($"Loaded total runs: {allRuns.Count} (Co-op: {allRuns.Count(r => r.IsMultiplayer)}, Solo: {allRuns.Count(r => !r.IsMultiplayer)}, Modded: {allRuns.Count(r => r.HasModdedContent)}, Vanilla: {allRuns.Count(r => !r.HasModdedContent)})");
if (allRuns.Count == 0)
    throw new Exception("Expected > 0 real history runs");

var reportAll = AnalyticsAggregator.BuildReport(allRuns, new AnalyticsFilter { VanillaOnly = false });
var reportVanilla = AnalyticsAggregator.BuildReport(allRuns, new AnalyticsFilter { VanillaOnly = true });
if (reportVanilla.FilteredRunsCount > reportAll.FilteredRunsCount)
    throw new Exception("VanillaOnly count cannot exceed IncludeModded count");

Console.WriteLine($"Test 2a OK (IncludeModded): runs={reportAll.FilteredRunsCount}, finished={reportAll.FinishedRuns}, wins={reportAll.Wins}, cards_tracked={reportAll.CardStats.Count}, teammates={reportAll.TeammateStats.Count}");
Console.WriteLine($"Test 2b OK (VanillaOnly)  : runs={reportVanilla.FilteredRunsCount}, finished={reportVanilla.FinishedRuns}, wins={reportVanilla.Wins}, cards_tracked={reportVanilla.CardStats.Count}, teammates={reportVanilla.TeammateStats.Count}");
foreach (var cr in reportAll.CharacterStats.Take(6))
{
    Console.WriteLine($"  Char {cr.Character}: total={cr.Total}, finished={cr.Finished}, wins={cr.Wins}, avgFloor={cr.AvgFloor:0.0}");
}

// 3. Test ZhLocalizationIndex against real game dir & .run IDs
string gameDir = Environment.GetEnvironmentVariable("STS2_GAME_DIR")
    ?? (Directory.Exists(@"D:\steam\steamapps\common\Slay the Spire 2")
        ? @"D:\steam\steamapps\common\Slay the Spire 2"
        : @"C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2");
var zhIndex = ZhLocalizationIndex.LoadFromGameDir(gameDir);
Console.WriteLine($"Test 3a: ZhLocalizationIndex loaded {zhIndex.LoadedFileCount} files, {zhIndex.TotalEntryCount} keys.");
int unresolvedChars = 0;
foreach (var ch in reportAll.AvailableCharacters)
{
    string zh = zhIndex.ResolveCharacter(ch);
    Console.WriteLine($"  Char {ch} -> {zh}");
    if (string.Equals(zh, ch, StringComparison.OrdinalIgnoreCase))
    {
        unresolvedChars++;
    }
}
if (unresolvedChars > 0)
{
    throw new Exception($"Expected 0 unresolved characters, got {unresolvedChars}");
}

int cardsResolved = reportAll.CardStats.Count(c => !string.Equals(zhIndex.ResolveCard(c.CardId), AnalyticsAggregator.NormalizeModelId(c.CardId), StringComparison.OrdinalIgnoreCase));
Console.WriteLine($"Test 3b: Card localization {cardsResolved}/{reportAll.CardStats.Count} resolved.");
foreach (string sampleCard in new[] { "HERMIT-LONE_WOLF", "HERMIT-ADAPT", "HERMIT-TRACKING_SHOT", "HERMIT-STRIKE_HERMIT", "GUARDIAN-ANCIENT_CONSTRUCT", "CATFALL2-GUARDIAN_CHARACTER", "LEX_NINJA2_CARD_STRIKE_NINJA" })
{
    string resolved = sampleCard.Contains("CHARACTER") ? zhIndex.ResolveCharacter(sampleCard) : zhIndex.ResolveCard(sampleCard);
    Console.WriteLine($"  Sample {sampleCard} -> {resolved}");
}

// 4. Test CardPoolIndex separation for IRONCLAD and HERMIT-HERMIT
string vocabDir = Path.GetDirectoryName(vocabJson) ?? "";
var cardPoolIndex = new CardPoolIndex();
cardPoolIndex.LoadFromVocabAndLoc(vocabDir, zhIndex);
Console.WriteLine($"Test 4a: CardPoolIndex loaded {cardPoolIndex.DiskEntryCount} disk entries, ModPckOwners={zhIndex.ModPckCardOwners.Count}.");

var reportIronclad = AnalyticsAggregator.BuildReport(allRuns, new AnalyticsFilter { VanillaOnly = true, Character = "IRONCLAD" });
var ironOwn = reportIronclad.CardStats.Where(c => cardPoolIndex.IsOwnedByCharacter(c.CardId, "IRONCLAD")).ToList();
var ironOther = reportIronclad.CardStats.Where(c => !cardPoolIndex.IsOwnedByCharacter(c.CardId, "IRONCLAD")).ToList();
Console.WriteLine($"Test 4b (IRONCLAD Vanilla): own={ironOwn.Count}, other={ironOther.Count}");
if (ironOwn.Count == 0 || ironOther.Count == 0)
    throw new Exception("Expected both own and other cards for IRONCLAD");
if (!ironOther.Any(c => c.CardId == "INFINITE_BLADES") || ironOwn.Any(c => c.CardId == "INFINITE_BLADES"))
    throw new Exception("Expected INFINITE_BLADES in other (not IRONCLAD own)");
if (!ironOwn.Any(c => c.CardId == "OFFERING"))
    throw new Exception("Expected OFFERING in IRONCLAD own");
Console.WriteLine("  Top 5 IRONCLAD own:");
foreach (var c in ironOwn.Take(5))
    Console.WriteLine($"    {zhIndex.ResolveCard(c.CardId)} ({c.CardId}) {c.Picked}/{c.Offered} ({100.0 * c.PickRate:0.0}%)");
Console.WriteLine("  Top 5 IRONCLAD other:");
foreach (var c in ironOther.Take(5))
{
    cardPoolIndex.TryGetOwner(c.CardId, out var ow);
    string owStr = ow == null ? "OTHER" : (string.IsNullOrEmpty(ow.CharacterId) ? CardPoolIndex.GetPoolLabelZh(ow.PoolKind) : zhIndex.ResolveCharacter(ow.CharacterId));
    Console.WriteLine($"    {zhIndex.ResolveCard(c.CardId)} [{owStr}] {c.Picked}/{c.Offered} ({100.0 * c.PickRate:0.0}%)");
}

// Regression test: pseudo-characters in ModelDb.All (e.g. ROTATING_CHARACTER / RANDOM_CHARACTER) must not overwrite real character pools
cardPoolIndex.SetLive("OFFERING", "ROTATING_CHARACTER", "CHARACTER", overwrite: true);
cardPoolIndex.SetLive("THRASH", "RANDOM_CHARACTER", "CHARACTER", overwrite: true);
if (!cardPoolIndex.IsOwnedByCharacter("OFFERING", "IRONCLAD") || !cardPoolIndex.IsOwnedByCharacter("THRASH", "IRONCLAD"))
    throw new Exception("Pseudo-character SetLive overwrote IRONCLAD ownership!");

if (!cardPoolIndex.IsOwnedByCharacter("HERMIT-LONE_WOLF", "HERMIT-HERMIT"))
    throw new Exception("Expected HERMIT-LONE_WOLF owned by HERMIT-HERMIT");
if (cardPoolIndex.IsOwnedByCharacter("INFINITE_BLADES", "HERMIT-HERMIT"))
    throw new Exception("Expected INFINITE_BLADES NOT owned by HERMIT-HERMIT");

// 5. Test English localization & bilingual helpers
var enIndex = ZhLocalizationIndex.LoadFromGameDir(gameDir, "eng");
Console.WriteLine($"Test 5a: English index loaded {enIndex.LoadedFileCount} files, {enIndex.TotalEntryCount} keys.");
if (enIndex.TotalEntryCount <= 1000)
    throw new Exception($"Expected > 1000 English keys, got {enIndex.TotalEntryCount}");
string ironEn = enIndex.ResolveCharacter("IRONCLAD");
if (!ironEn.Contains("Ironclad", StringComparison.OrdinalIgnoreCase))
    throw new Exception($"Expected Ironclad in English, got {ironEn}");
if (enIndex.ResolveCard("OFFERING") != "Offering")
    throw new Exception($"Expected Offering in English, got {enIndex.ResolveCard("OFFERING")}");
if (enIndex.ResolveCard("INFINITE_BLADES") != "Infinite Blades")
    throw new Exception($"Expected Infinite Blades in English, got {enIndex.ResolveCard("INFINITE_BLADES")}");
if (CardPoolIndex.GetPoolLabel("COLORLESS", false) != "Colorless" || CardPoolIndex.GetPoolLabel("COLORLESS", true) != "无色")
    throw new Exception("CardPoolIndex.GetPoolLabel bilingual mismatch");
if (awards.Any(a => string.IsNullOrWhiteSpace(a.ValueTextEn)))
    throw new Exception("Expected all awards to populate ValueTextEn");

Console.WriteLine("ALL VERIFY_ANALYTICS CHECKS PASSED!");
