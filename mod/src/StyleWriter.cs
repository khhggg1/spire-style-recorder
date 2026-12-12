using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using SpireAdvisor;
using SpireStyleRecorder.Stats;

namespace SpireStyleRecorder;

internal sealed class StyleWriter : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private readonly BlockingCollection<Action> _queue = new(new ConcurrentQueue<Action>());
    private readonly Thread _thread;
    private volatile bool _disposed;

    public StyleWriter()
    {
        _thread = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "SpireStyleWriter",
        };
        _thread.Start();
    }

    public void StartRun(string runDir, JsonObject initialMeta, bool withFramesDir)
    {
        Enqueue(() =>
        {
            Directory.CreateDirectory(runDir);
            if (withFramesDir)
            {
                Directory.CreateDirectory(Path.Combine(runDir, "frames"));
            }
            WriteMetaSync(runDir, initialMeta);
        });
    }

    public void UpdateMeta(string runDir, JsonObject meta)
    {
        Enqueue(() => WriteMetaSync(runDir, meta));
    }

    public void WriteWhoCarried(string runDir, WhoCarriedSummary summary)
    {
        string json = JsonSerializer.Serialize(summary, PrettyJson) + "\n";
        Enqueue(() =>
        {
            Directory.CreateDirectory(runDir);
            string path = Path.Combine(runDir, "who_carried.json");
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, json, Utf8NoBom);
            File.Move(tmp, path, overwrite: true);
        });
    }

    public void WriteStep(string runDir, string? frameRelPath, byte[]? frameBytes, JsonObject stepRecord)
    {
        Enqueue(() =>
        {
            Directory.CreateDirectory(runDir);
            if (!string.IsNullOrEmpty(frameRelPath) && frameBytes != null)
            {
                string fullFramePath = Path.Combine(runDir, frameRelPath);
                string? frameParent = Path.GetDirectoryName(fullFramePath);
                if (!string.IsNullOrEmpty(frameParent))
                {
                    Directory.CreateDirectory(frameParent);
                }
                File.WriteAllBytes(fullFramePath, frameBytes);
            }
            string stepsPath = Path.Combine(runDir, "steps.jsonl");
            File.AppendAllText(stepsPath, stepRecord.ToJsonString() + "\n", Utf8NoBom);
        });
    }

    public void Flush(int timeoutMs = 1500)
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            using ManualResetEventSlim done = new(false);
            Enqueue(() => done.Set());
            done.Wait(timeoutMs);
        }
        catch { }
    }

    private void Enqueue(Action work)
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            _queue.Add(work);
        }
        catch (InvalidOperationException)
        {
            // Queue completed during shutdown.
        }
    }

    private void RunLoop()
    {
        try
        {
            foreach (Action work in _queue.GetConsumingEnumerable())
            {
                try
                {
                    work();
                }
                catch (Exception e)
                {
                    Log.Warn("StyleWriter task error: " + e.Message);
                }
            }
        }
        catch (Exception e)
        {
            Log.Warn("StyleWriter loop exited: " + e.Message);
        }
    }

    private static void WriteMetaSync(string runDir, JsonObject meta)
    {
        Directory.CreateDirectory(runDir);
        string metaPath = Path.Combine(runDir, "meta.json");
        string tmpPath = metaPath + ".tmp";
        File.WriteAllText(tmpPath, meta.ToJsonString(PrettyJson) + "\n", Utf8NoBom);
        File.Move(tmpPath, metaPath, overwrite: true);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            _queue.CompleteAdding();
            _thread.Join(3000);
        }
        catch { }
        try { _queue.Dispose(); } catch { }
    }
}
