using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Godot;
using SpireStyleRecorder.Stats;

namespace SpireStyleRecorder.Ui;

/// <summary>
/// Pure-managed lazy offline asset index scanning any player's local mods\ and Steam Workshop (2868840) .pck files.
/// Extracts card portraits and character icons on-demand via FileStream + Godot.Image (never calls LoadResourcePack,
/// Assembly.Load*, or P/Invoke), so it works even for uninstalled/disabled historical mod runs and is 100% Workshop-safe.
/// </summary>
internal sealed class ModAssetIndex
{
    private readonly struct PckSlice
    {
        public readonly ulong AbsOffset;
        public readonly ulong Size;

        public PckSlice(ulong absOffset, ulong size)
        {
            AbsOffset = absOffset;
            Size = size;
        }
    }

    private sealed class AssetRef
    {
        public readonly string PckPath;
        public readonly PckSlice Slice;
        public readonly Rect2? Region;

        public AssetRef(string pckPath, PckSlice slice, Rect2? region = null)
        {
            PckPath = pckPath;
            Slice = slice;
            Region = region;
        }
    }

    private static readonly Regex ImportPathRx = new("path\\s*=\\s*\"(res://[^\"]+)\"", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ExtResPathRx = new("\\[ext_resource\\b[^\\]]*path\\s*=\\s*\"(res://[^\"]+)\"", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RegionRectRx = new("region\\s*=\\s*Rect2\\(\\s*([-\\d.]+)\\s*,\\s*([-\\d.]+)\\s*,\\s*([-\\d.]+)\\s*,\\s*([-\\d.]+)\\s*\\)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly string[] CardExcludedTokens =
    {
        "atlas", "outline", "border", "frame", "placeholder", "glow", "shadow",
        "banner", "energy", "hand", "animation", "animations/", "power_atlas",
        "relic", "potion", "locked", "_lock", "char_select", "characterselect",
        "multiplayer_hand", "bg.", "_bg", "back.", "_back",
    };

    private static readonly string[] CharExcludedTokens =
    {
        "locked", "outline", "hand", "_die", "die_", "_hurt", "hurt_", "attack",
        "part_", "fx/", "energy", "mp_", "trail", "shadow", "_bg", "bg.", "card_atlas",
    };

    private static readonly string[] CompoundCardTokens =
    {
        "_MOD_CARD_", "_CARD_", "CARD_",
    };

    private readonly Dictionary<string, AssetRef> _cardsScoped = new(StringComparer.OrdinalIgnoreCase); // "PCKKEY:CARDKEY"
    private readonly Dictionary<string, AssetRef> _cardsGlobal = new(StringComparer.OrdinalIgnoreCase); // "CARDKEY"
    private readonly Dictionary<string, AssetRef> _chars = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _pckKeys = new();

    // Main-thread GPU texture cache
    private readonly Dictionary<string, ImageTexture?> _baseTexCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D?> _cardTexCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Texture2D?> _charTexCache = new(StringComparer.OrdinalIgnoreCase);

    public int PckCount { get; private set; }
    public int CardCount => _cardsGlobal.Count;
    public int CharCount => _chars.Count;

    public static ModAssetIndex LoadFromGameDir(string? gameDir)
    {
        ModAssetIndex idx = new ModAssetIndex();
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return idx;
        }

        // 1. Local mods directory
        string localMods = Path.Combine(gameDir, "mods");
        if (Directory.Exists(localMods))
        {
            idx.ScanDir(localMods);
        }

        // 2. Steam Workshop directory for Slay the Spire 2 (appId 2868840)
        try
        {
            string workshop = Path.GetFullPath(Path.Combine(gameDir, "..", "..", "workshop", "content", "2868840"));
            if (Directory.Exists(workshop))
            {
                idx.ScanDir(workshop);
            }
        }
        catch
        {
            // Ignore non-standard install layouts
        }

        idx._pckKeys.Sort((a, b) => b.Length.CompareTo(a.Length));
        return idx;
    }

    private void ScanDir(string rootDir)
    {
        try
        {
            foreach (string pck in Directory.EnumerateFiles(rootDir, "*.pck", SearchOption.AllDirectories))
            {
                string fn = Path.GetFileName(pck);
                if (fn.Equals("SlayTheSpire2.pck", StringComparison.OrdinalIgnoreCase)
                    || fn.Equals("SpireStyleRecorder.pck", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                IndexPck(pck);
            }
        }
        catch
        {
            // Skip unreadable folders
        }
    }

    private void IndexPck(string pckPath)
    {
        try
        {
            using FileStream fs = new FileStream(pckPath, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite);
            using BinaryReader br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

            if (fs.Length < 24)
            {
                return;
            }
            byte[] magic = br.ReadBytes(4);
            if (magic.Length != 4 || magic[0] != (byte)'G' || magic[1] != (byte)'D' || magic[2] != (byte)'P' || magic[3] != (byte)'C')
            {
                return;
            }

            uint packVersion = br.ReadUInt32();
            br.ReadUInt32(); // major
            br.ReadUInt32(); // minor
            br.ReadUInt32(); // patch

            ulong fileBase = 0;
            if (packVersion >= 2)
            {
                uint flags = br.ReadUInt32();
                if ((flags & 1u) != 0)
                {
                    return; // Encrypted directory
                }
                fileBase = br.ReadUInt64();
            }

            if (packVersion >= 3)
            {
                ulong dirOffset = br.ReadUInt64();
                if (dirOffset >= (ulong)fs.Length)
                {
                    return;
                }
                fs.Seek((long)dirOffset, SeekOrigin.Begin);
            }
            else
            {
                fs.Seek(16 * 4, SeekOrigin.Current);
            }

            if (fs.Position + 4 > fs.Length)
            {
                return;
            }
            uint fileCount = br.ReadUInt32();
            if (fileCount > 500_000)
            {
                return;
            }

            Dictionary<string, PckSlice> entries = new(StringComparer.OrdinalIgnoreCase);
            for (uint i = 0; i < fileCount; i++)
            {
                if (fs.Position + 4 > fs.Length)
                {
                    break;
                }
                int pathLen = br.ReadInt32();
                if (pathLen <= 0 || pathLen > 4096 || fs.Position + pathLen + 16 > fs.Length)
                {
                    break;
                }
                byte[] pathBytes = br.ReadBytes(pathLen);
                string rawPath = Encoding.UTF8.GetString(pathBytes).TrimEnd('\0').Replace('\\', '/');
                if (rawPath.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
                {
                    rawPath = rawPath.Substring(6);
                }
                ulong offset = br.ReadUInt64();
                ulong size = br.ReadUInt64();
                br.ReadBytes(16); // md5
                if (packVersion >= 2)
                {
                    br.ReadUInt32(); // file flags
                }
                ulong absOff = fileBase + offset;
                if (absOff + size <= (ulong)fs.Length)
                {
                    entries[rawPath] = new PckSlice(absOff, size);
                }
            }

            if (entries.Count == 0)
            {
                return;
            }

            PckCount++;
            string pckStem = Path.GetFileNameWithoutExtension(pckPath);
            string pckKey = CompactKey(pckStem);
            if (!string.IsNullOrEmpty(pckKey) && !_pckKeys.Contains(pckKey))
            {
                _pckKeys.Add(pckKey);
            }

            int bestCharScore = 0;
            AssetRef? bestCharRef = null;
            string bestCharStem = "";

            foreach (var kv in entries)
            {
                string path = kv.Key;
                string lower = path.ToLowerInvariant();
                PckSlice slice = kv.Value;

                // Pattern A: AtlasTexture .tres card sprite (Downfall family: Automaton, Hermit, SlimeBoss, Awakened, etc.)
                if (lower.EndsWith(".tres", StringComparison.Ordinal) && slice.Size > 0 && slice.Size < 4096
                    && lower.Contains("card", StringComparison.Ordinal)
                    && (lower.Contains(".sprites/", StringComparison.Ordinal) || lower.Contains("card_atlas", StringComparison.Ordinal)))
                {
                    string txt = ReadUtf8(fs, slice);
                    if (txt.Contains("AtlasTexture", StringComparison.OrdinalIgnoreCase))
                    {
                        Match pm = ExtResPathRx.Match(txt);
                        Match rm = RegionRectRx.Match(txt);
                        if (pm.Success && rm.Success
                            && TryParseFloat(rm.Groups[1].Value, out float rx)
                            && TryParseFloat(rm.Groups[2].Value, out float ry)
                            && TryParseFloat(rm.Groups[3].Value, out float rw)
                            && TryParseFloat(rm.Groups[4].Value, out float rh)
                            && rw > 4f && rh > 4f)
                        {
                            if (TryResolveImport(fs, entries, pm.Groups[1].Value, out PckSlice atlasSlice))
                            {
                                string stem = Path.GetFileNameWithoutExtension(path);
                                RegisterCard(pckKey, stem, new AssetRef(pckPath, atlasSlice, new Rect2(rx, ry, rw, rh)));
                            }
                        }
                    }
                    continue;
                }

                // Pattern B: Imported single card portrait (.png.import / .webp.import)
                if (lower.EndsWith(".png.import", StringComparison.Ordinal) || lower.EndsWith(".webp.import", StringComparison.Ordinal))
                {
                    string imgPath = path.Substring(0, path.Length - ".import".Length);
                    string imgLower = imgPath.ToLowerInvariant();
                    string stem = Path.GetFileNameWithoutExtension(imgPath);

                    if (LooksLikeCardPortrait(imgLower))
                    {
                        if (TryResolveImportSlice(fs, slice, entries, out PckSlice ctex))
                        {
                            RegisterCard(pckKey, stem, new AssetRef(pckPath, ctex));
                        }
                    }

                    int cScore = ScoreCharacterIcon(imgLower);
                    if (cScore > bestCharScore && TryResolveImportSlice(fs, slice, entries, out PckSlice charCtex))
                    {
                        bestCharScore = cScore;
                        bestCharRef = new AssetRef(pckPath, charCtex);
                        bestCharStem = stem;
                    }
                    continue;
                }

                // Pattern C: Loose raw .png / .webp inside .pck
                if (lower.EndsWith(".png", StringComparison.Ordinal) || lower.EndsWith(".webp", StringComparison.Ordinal))
                {
                    string stem = Path.GetFileNameWithoutExtension(path);
                    if (LooksLikeCardPortrait(lower))
                    {
                        RegisterCard(pckKey, stem, new AssetRef(pckPath, slice));
                    }
                    int cScore = ScoreCharacterIcon(lower);
                    if (cScore > bestCharScore)
                    {
                        bestCharScore = cScore;
                        bestCharRef = new AssetRef(pckPath, slice);
                        bestCharStem = stem;
                    }
                }
            }

            // Pattern D: Register best character icon for this .pck
            if (bestCharRef != null)
            {
                if (!string.IsNullOrEmpty(pckKey))
                {
                    _chars.TryAdd(pckKey, bestCharRef);
                }
                string stemKey = CompactKey(bestCharStem);
                if (!string.IsNullOrEmpty(stemKey))
                {
                    _chars.TryAdd(stemKey, bestCharRef);
                }
            }
        }
        catch
        {
            // Skip unreadable/corrupt .pck cleanly
        }
    }

    private void RegisterCard(string pckKey, string rawStem, AssetRef asset)
    {
        string ck = CompactKey(rawStem);
        if (string.IsNullOrEmpty(ck))
        {
            return;
        }
        if (!string.IsNullOrEmpty(pckKey))
        {
            _cardsScoped.TryAdd(pckKey + ":" + ck, asset);
            // If filename is prefixed with mod name (e.g. WTW_CARD_FOO), also index stripped suffix
            foreach (string tok in CompoundCardTokens)
            {
                string upper = rawStem.ToUpperInvariant();
                int ti = upper.IndexOf(tok, StringComparison.Ordinal);
                if (ti >= 0 && ti + tok.Length < upper.Length)
                {
                    string tail = CompactKey(upper.Substring(ti + tok.Length));
                    if (!string.IsNullOrEmpty(tail))
                    {
                        _cardsScoped.TryAdd(pckKey + ":" + tail, asset);
                        _cardsGlobal.TryAdd(tail, asset);
                    }
                }
            }
        }
        _cardsGlobal.TryAdd(ck, asset);
    }

    public Texture2D? GetCardPortrait(string? rawId)
    {
        string norm = AnalyticsAggregator.NormalizeModelId(rawId);
        if (string.IsNullOrEmpty(norm))
        {
            return null;
        }
        if (_cardTexCache.TryGetValue(norm, out Texture2D? cached))
        {
            return cached;
        }

        AssetRef? found = FindCardAsset(norm);
        Texture2D? tex = found != null ? DecodeAsset(found) : null;
        _cardTexCache[norm] = tex;
        return tex;
    }

    public Texture2D? GetCharacterIcon(string? rawCharId)
    {
        string norm = AnalyticsAggregator.NormalizeCharacterId(rawCharId);
        if (string.IsNullOrEmpty(norm))
        {
            return null;
        }
        if (_charTexCache.TryGetValue(norm, out Texture2D? cached))
        {
            return cached;
        }

        AssetRef? found = FindCharAsset(norm);
        Texture2D? tex = found != null ? DecodeAsset(found) : null;
        _charTexCache[norm] = tex;
        return tex;
    }

    private AssetRef? FindCardAsset(string normId)
    {
        string upper = normId.ToUpperInvariant();
        string fullCompact = CompactKey(upper);

        // 1. Dash prefix (e.g. HERMIT-LONE_WOLF, AUTOMATON-FULL_RELEASE)
        int dash = upper.IndexOf('-');
        if (dash > 0 && dash + 1 < upper.Length)
        {
            string pfx = CompactKey(upper.Substring(0, dash));
            string tail = CompactKey(upper.Substring(dash + 1));
            if (_cardsScoped.TryGetValue(pfx + ":" + tail, out AssetRef? scopedHit))
            {
                return scopedHit;
            }
            if (_cardsGlobal.TryGetValue(tail, out AssetRef? tailHit))
            {
                return tailHit;
            }
        }

        // 2. Compound token prefix (e.g. LEX_NINJA2_CARD_ABRASIVE_STRIKE, WTW_CARD_FOO)
        foreach (string tok in CompoundCardTokens)
        {
            int ti = upper.IndexOf(tok, StringComparison.Ordinal);
            if (ti >= 0 && ti + tok.Length < upper.Length)
            {
                string pfx = ti > 0 ? CompactKey(upper.Substring(0, ti)) : "";
                string tail = CompactKey(upper.Substring(ti + tok.Length));
                if (!string.IsNullOrEmpty(pfx) && _cardsScoped.TryGetValue(pfx + ":" + tail, out AssetRef? scopedHit))
                {
                    return scopedHit;
                }
                if (_cardsGlobal.TryGetValue(tail, out AssetRef? tailHit))
                {
                    return tailHit;
                }
            }
        }

        // 3. Full compact match
        if (_cardsGlobal.TryGetValue(fullCompact, out AssetRef? hit))
        {
            return hit;
        }

        // 4. Match against known pckKey prefix
        foreach (string pk in _pckKeys)
        {
            if (pk.Length >= 3 && fullCompact.StartsWith(pk, StringComparison.Ordinal) && fullCompact.Length > pk.Length)
            {
                string tail = fullCompact.Substring(pk.Length);
                if (_cardsScoped.TryGetValue(pk + ":" + tail, out AssetRef? hit2))
                {
                    return hit2;
                }
                if (_cardsGlobal.TryGetValue(tail, out AssetRef? hit3))
                {
                    return hit3;
                }
            }
        }

        return null;
    }

    private AssetRef? FindCharAsset(string normCharId)
    {
        string upper = normCharId.ToUpperInvariant();
        string fullCompact = CompactKey(upper);
        if (_chars.TryGetValue(fullCompact, out AssetRef? exact))
        {
            return exact;
        }
        int dash = upper.IndexOf('-');
        if (dash > 0)
        {
            string pfx = CompactKey(upper.Substring(0, dash));
            if (_chars.TryGetValue(pfx, out AssetRef? pfxHit))
            {
                return pfxHit;
            }
            string tail = CompactKey(upper.Substring(dash + 1));
            if (_chars.TryGetValue(tail, out AssetRef? tailHit))
            {
                return tailHit;
            }
        }
        foreach (string pk in _pckKeys)
        {
            if (pk.Length >= 3 && fullCompact.Contains(pk, StringComparison.Ordinal) && _chars.TryGetValue(pk, out AssetRef? hit))
            {
                return hit;
            }
        }
        return null;
    }

    private Texture2D? DecodeAsset(AssetRef asset)
    {
        try
        {
            string baseKey = $"{asset.PckPath}@{asset.Slice.AbsOffset}";
            if (!_baseTexCache.TryGetValue(baseKey, out ImageTexture? baseTex))
            {
                baseTex = DecodeSliceToImageTexture(asset.PckPath, asset.Slice);
                _baseTexCache[baseKey] = baseTex;
            }
            if (baseTex == null)
            {
                return null;
            }
            if (asset.Region is Rect2 reg)
            {
                return new AtlasTexture
                {
                    Atlas = baseTex,
                    Region = reg,
                    FilterClip = true,
                };
            }
            return baseTex;
        }
        catch
        {
            return null;
        }
    }

    private static ImageTexture? DecodeSliceToImageTexture(string pckPath, PckSlice slice)
    {
        try
        {
            if (slice.Size < 12 || slice.Size > 32UL * 1024UL * 1024UL)
            {
                return null;
            }
            using FileStream fs = new FileStream(pckPath, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite);
            fs.Seek((long)slice.AbsOffset, SeekOrigin.Begin);
            byte[] buf = new byte[(int)slice.Size];
            int read = 0;
            while (read < buf.Length)
            {
                int n = fs.Read(buf, read, buf.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < 12)
            {
                return null;
            }

            // Locate embedded WEBP ("RIFF....WEBP") or PNG ("\x89PNG") payload (raw file or GST2 .ctex wrapper)
            int scanLim = Math.Min(read - 12, 160);
            int webpOff = -1;
            int pngOff = -1;
            for (int i = 0; i <= scanLim; i++)
            {
                if (buf[i] == (byte)'R' && buf[i + 1] == (byte)'I' && buf[i + 2] == (byte)'F' && buf[i + 3] == (byte)'F'
                    && buf[i + 8] == (byte)'W' && buf[i + 9] == (byte)'E' && buf[i + 10] == (byte)'B' && buf[i + 11] == (byte)'P')
                {
                    webpOff = i;
                    break;
                }
                if (buf[i] == 0x89 && buf[i + 1] == (byte)'P' && buf[i + 2] == (byte)'N' && buf[i + 3] == (byte)'G')
                {
                    pngOff = i;
                    break;
                }
            }

            Image img = new Image();
            Error err = Error.Failed;
            if (webpOff >= 0)
            {
                byte[] payload = webpOff == 0 && read == buf.Length ? buf : buf.AsSpan(webpOff, read - webpOff).ToArray();
                err = img.LoadWebpFromBuffer(payload);
            }
            else if (pngOff >= 0)
            {
                byte[] payload = pngOff == 0 && read == buf.Length ? buf : buf.AsSpan(pngOff, read - pngOff).ToArray();
                err = img.LoadPngFromBuffer(payload);
            }
            if (err != Error.Ok || img.IsEmpty())
            {
                return null;
            }
            return ImageTexture.CreateFromImage(img);
        }
        catch
        {
            return null;
        }
    }

    private static bool TryResolveImport(FileStream fs, Dictionary<string, PckSlice> entries, string resPath, out PckSlice target)
    {
        target = default;
        string clean = resPath.Trim().Replace('\\', '/');
        if (clean.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
        {
            clean = clean.Substring(6);
        }
        if (entries.TryGetValue(clean + ".import", out PckSlice impSlice))
        {
            return TryResolveImportSlice(fs, impSlice, entries, out target);
        }
        if (entries.TryGetValue(clean, out target))
        {
            return true;
        }
        return false;
    }

    private static bool TryResolveImportSlice(FileStream fs, PckSlice impSlice, Dictionary<string, PckSlice> entries, out PckSlice ctexSlice)
    {
        ctexSlice = default;
        if (impSlice.Size == 0 || impSlice.Size > 8192)
        {
            return false;
        }
        string txt = ReadUtf8(fs, impSlice);
        Match m = ImportPathRx.Match(txt);
        if (!m.Success)
        {
            return false;
        }
        string targetPath = m.Groups[1].Value.Replace('\\', '/');
        if (targetPath.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
        {
            targetPath = targetPath.Substring(6);
        }
        return entries.TryGetValue(targetPath, out ctexSlice);
    }

    private static bool LooksLikeCardPortrait(string lowerPath)
    {
        if (!lowerPath.Contains("/card", StringComparison.Ordinal) && !lowerPath.Contains("portrait", StringComparison.Ordinal))
        {
            return false;
        }
        foreach (string ex in CardExcludedTokens)
        {
            if (lowerPath.Contains(ex, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static int ScoreCharacterIcon(string lowerPath)
    {
        foreach (string ex in CharExcludedTokens)
        {
            if (lowerPath.Contains(ex, StringComparison.Ordinal))
            {
                return 0;
            }
        }
        string fn = Path.GetFileName(lowerPath);
        if (fn == "character_icon.png" || fn == "character_icon.webp") return 100;
        if (fn.Contains("character_icon_char_name", StringComparison.Ordinal)) return 95;
        if (fn.StartsWith("char_select_", StringComparison.Ordinal) || fn.StartsWith("characterselect_", StringComparison.Ordinal)) return 85;
        if (fn.EndsWith("select.png", StringComparison.Ordinal) || fn.EndsWith("select.webp", StringComparison.Ordinal)) return 80;
        if (lowerPath.Contains("charui", StringComparison.Ordinal) && fn.Contains("icon", StringComparison.Ordinal)) return 75;
        return 0;
    }

    private static string ReadUtf8(FileStream fs, PckSlice slice)
    {
        long prev = fs.Position;
        try
        {
            fs.Seek((long)slice.AbsOffset, SeekOrigin.Begin);
            byte[] data = new byte[(int)slice.Size];
            int n = fs.Read(data, 0, data.Length);
            return Encoding.UTF8.GetString(data, 0, Math.Max(0, n));
        }
        finally
        {
            fs.Seek(prev, SeekOrigin.Begin);
        }
    }

    private static bool TryParseFloat(string s, out float value)
    {
        return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static string CompactKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }
        StringBuilder sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9'))
            {
                sb.Append(char.ToUpperInvariant(ch));
            }
        }
        return sb.ToString();
    }
}
