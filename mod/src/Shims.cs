using System;
using System.Collections.Generic;
using System.IO;
using Godot;

namespace SpireAdvisor
{
    /// <summary>Minimal logger shim consumed by the reused SpireAdvisor encoder/scanner files.</summary>
    public static class Log
    {
        private static readonly object _lock = new();
        private static StreamWriter? _w;

        public static string Dir = "";

        public static void Open(string dir)
        {
            lock (_lock)
            {
                try
                {
                    Dir = dir;
                    Directory.CreateDirectory(dir);
                    _w?.Dispose();
                    _w = new StreamWriter(Path.Combine(dir, "recorder.log"), append: true) { AutoFlush = true };
                }
                catch (Exception e)
                {
                    try { Console.WriteLine("[SpireStyleRecorder] ERROR Log.Open failed: " + e.Message); } catch { }
                }
            }
        }

        public static void Info(string s) => Write("INFO", s);

        public static void Warn(string s) => Write("WARN", s);

        public static void Error(string s) => Write("ERROR", s);

        private static void Write(string level, string s)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + " " + level + " " + s;
            lock (_lock)
            {
                try { _w?.WriteLine(line); } catch { }
                try { Console.WriteLine("[SpireStyleRecorder] " + line); } catch { }
            }
        }
    }

    /// <summary>Minimal Config shim providing NormalizeLanguage for SpireAdvisor.Decisions.Labels.</summary>
    public static class Config
    {
        public static string NormalizeLanguage(string? lang)
        {
            if (string.IsNullOrWhiteSpace(lang))
            {
                return "auto";
            }
            string low = lang.Trim().ToLowerInvariant();
            if (low is "zh" or "zhs" or "zht" or "zh-cn" or "zh_cn" or "zh-tw" or "zh_tw" or "chinese")
            {
                return "zh";
            }
            if (low is "en" or "eng" or "en-us" or "en_us" or "en-gb" or "en_gb" or "english")
            {
                return "en";
            }
            return "auto";
        }
    }

    /// <summary>Bridge for DrawKnowledgeTracker to access the active Scanner RunContext.</summary>
    internal static class Entry
    {
        public static SpireStyleRecorder.RecorderLoop? Loop => SpireStyleRecorder.Entry.Loop;
    }
}

namespace SpireAdvisor.Game
{
    /// <summary>Minimal Assist shim providing FindAll&lt;T&gt; for SpireAdvisor.Decisions.Scanner.</summary>
    public static class Assist
    {
        public static List<T> FindAll<T>(Node start) where T : Node
        {
            List<T> found = new List<T>();
            Rec(start, found);
            return found;
        }

        private static void Rec<T>(Node n, List<T> found) where T : Node
        {
            if (!GodotObject.IsInstanceValid(n))
            {
                return;
            }
            if (n is T t)
            {
                found.Add(t);
            }
            foreach (Node c in n.GetChildren())
            {
                Rec(c, found);
            }
        }
    }
}
