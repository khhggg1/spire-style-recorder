using System;
using System.Collections.Generic;

// Pure-managed no-op shims replacing offline-host-only classes excluded from SpireStyleRecorder.csproj
// to comply with Slay the Spire 2 Steam Workshop mod rules (no P/Invoke, no Process, no AssemblyLoadContext,
// no System.Reflection.Emit).

namespace SpireHost.Engine
{
    public static class HostProfile
    {
        public static readonly bool On = false;
        public static string[] EncNames = Array.Empty<string>();
        public static void EncLapStart() { }
        public static void EncLap(int section) { }
    }
}

namespace SpireHost.Boot
{
    public static class GameAssemblies
    {
        public const string PinnedVersion = "v0.114.0";
    }
}

namespace SpireHost.Obs.Vocab
{
    public static class SlotNameScan
    {
        public static SortedSet<string> Scan(out int methods)
        {
            methods = 0;
            return new SortedSet<string>(StringComparer.Ordinal);
        }
    }
}
