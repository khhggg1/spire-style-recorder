using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace SpireStyleRecorder.Ui;

internal sealed class LineSeries
{
    public string Name { get; set; } = "";
    public Color Color { get; set; } = UiTheme.SkyCyan;
    public List<(double Value, Color? PointColor)> Points { get; set; } = new();
    public bool FillArea { get; set; }
}

/// <summary>
/// Single shared animation clock for all charts on the active tab.
/// Uses ONE Tween.TweenMethod + scroll-viewport Y-culling so even 180-row lists run butter-smooth
/// and consume 0% CPU once the ~0.85s animation completes.
/// </summary>
internal sealed class ChartAnimationScope
{
    public float Elapsed { get; private set; }
    public float Duration { get; } = 0.85f;
    public bool Instant { get; set; }

    private readonly List<Control> _targets = new();
    private readonly List<Control> _fadeTargets = new();
    private Tween? _tween;
    private int _staggerCounter;

    public void Reset()
    {
        if (_tween != null && GodotObject.IsInstanceValid(_tween))
        {
            _tween.Kill();
        }
        _tween = null;
        _targets.Clear();
        _fadeTargets.Clear();
        Elapsed = 0f;
        _staggerCounter = 0;
    }

    public float NextBarDelay()
    {
        return MathF.Min(0.24f, (_staggerCounter++) * 0.022f);
    }

    public void Register(Control ctrl)
    {
        _targets.Add(ctrl);
    }

    public void RegisterCenterFade(Control ctrl)
    {
        _fadeTargets.Add(ctrl);
    }

    public float Progress(float delay, float animDuration)
    {
        if (Instant)
        {
            return 1f;
        }
        float t = Math.Clamp((Elapsed - delay) / MathF.Max(0.01f, animDuration), 0f, 1f);
        float inv = 1f - t;
        return 1f - inv * inv * inv;
    }

    public static float EaseOutBack(float t)
    {
        float x = Math.Clamp(t, 0f, 1f);
        const float c1 = 1.70158f;
        const float c3 = c1 + 1f;
        float u = x - 1f;
        return 1f + c3 * u * u * u + c1 * u * u;
    }

    public void Start(Node host)
    {
        if (_targets.Count == 0 && _fadeTargets.Count == 0)
        {
            return;
        }
        if (Instant || !GodotObject.IsInstanceValid(host))
        {
            Elapsed = Duration;
            ApplyFade(1f);
            RedrawAll(forceAll: true);
            return;
        }

        if (_tween != null && GodotObject.IsInstanceValid(_tween))
        {
            _tween.Kill();
        }
        Elapsed = 0f;
        ApplyFade(0f);
        RedrawAll(forceAll: true);

        try
        {
            _tween = host.CreateTween();
            _tween.TweenMethod(Callable.From<float>(OnTick), 0.0f, Duration, Duration);
        }
        catch
        {
            Elapsed = Duration;
            ApplyFade(1f);
            RedrawAll(forceAll: true);
        }
    }

    private void OnTick(float t)
    {
        Elapsed = t;
        bool finalFrame = t >= Duration - 0.001f;
        float pieProg = Progress(0.04f, 0.72f);
        float fadeA = finalFrame ? 1f : Math.Clamp((pieProg - 0.15f) / 0.55f, 0f, 1f);
        ApplyFade(fadeA);
        RedrawAll(forceAll: finalFrame);
    }

    private void ApplyFade(float alpha)
    {
        Color c = new(1f, 1f, 1f, alpha);
        for (int i = 0; i < _fadeTargets.Count; i++)
        {
            Control f = _fadeTargets[i];
            if (GodotObject.IsInstanceValid(f))
            {
                f.Modulate = c;
            }
        }
    }

    private void RedrawAll(bool forceAll)
    {
        float vpH = 1080f;
        if (!forceAll && _targets.Count > 0 && GodotObject.IsInstanceValid(_targets[0]))
        {
            try
            {
                vpH = _targets[0].GetViewport()?.GetVisibleRect().Size.Y ?? 1080f;
            }
            catch { }
        }

        for (int i = 0; i < _targets.Count; i++)
        {
            Control ctrl = _targets[i];
            if (!GodotObject.IsInstanceValid(ctrl) || !ctrl.IsVisibleInTree())
            {
                continue;
            }
            if (!forceAll)
            {
                float top = ctrl.GlobalPosition.Y;
                float bot = top + ctrl.Size.Y;
                if (bot < -48f || top > vpH + 48f)
                {
                    continue;
                }
            }
            ctrl.QueueRedraw();
        }
    }
}

/// <summary>
/// Pure-event-driven animated vector charts using Godot's native CanvasItem.Draw signal (ctrl.Draw += ...).
/// Zero dependency on Godot C# Source Generators; pre-allocated buffers minimize GC pressure during animation.
/// </summary>
internal static class UiCharts
{
    /// <summary>
    /// Sleek horizontal progress bar with pill track, subtle border, luminous two-stop gradient fill, top sheen, and sweep animation.
    /// </summary>
    public static Control MakeGradientBar(
        double ratio,
        Color startColor,
        Color endColor,
        float height = 10f,
        ChartAnimationScope? anim = null)
    {
        double clamped = Math.Clamp(ratio, 0.0, 1.0);
        float delay = anim?.NextBarDelay() ?? 0f;
        Control ctrl = new Control
        {
            CustomMinimumSize = new Vector2(90f, MathF.Max(height + 2f, 12f)),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        anim?.Register(ctrl);

        // Pre-allocated scratch buffers for zero-GC animation frames
        Vector2[] pts = new Vector2[4];
        Color[] cols = { startColor, endColor, endColor, startColor };
        Color track = new(0.042f, 0.058f, 0.098f, 0.96f);
        Color rim = new(0.75f, 0.84f, 0.98f, 0.14f);
        Color sheen = new(1f, 1f, 1f, 0.22f);

        ctrl.Resized += () => ctrl.QueueRedraw();
        ctrl.Draw += () =>
        {
            float w = ctrl.Size.X;
            float h = height;
            float y = (ctrl.Size.Y - h) * 0.5f;
            float r = h * 0.5f;
            if (w <= 4f)
            {
                return;
            }

            // Rounded background track + subtle hairline rim
            DrawPill(ctrl, 0f, y, w, h, r, track);
            ctrl.DrawLine(new Vector2(r, y + 0.5f), new Vector2(w - r, y + 0.5f), rim, 1f, antialiased: true);
            ctrl.DrawLine(new Vector2(r, y + h - 0.5f), new Vector2(w - r, y + h - 0.5f), rim, 1f, antialiased: true);

            float prog = anim != null ? anim.Progress(delay, 0.56f) : 1f;
            float fw = (float)(clamped * prog) * w;
            if (fw <= 0.5f)
            {
                return;
            }
            if (fw <= h)
            {
                ctrl.DrawCircle(new Vector2(fw * 0.5f, y + r), fw * 0.5f, endColor);
                return;
            }

            pts[0] = new Vector2(r, y);
            pts[1] = new Vector2(fw - r, y);
            pts[2] = new Vector2(fw - r, y + h);
            pts[3] = new Vector2(r, y + h);
            ctrl.DrawPolygon(pts, cols);
            ctrl.DrawCircle(new Vector2(r, y + r), r, startColor);
            ctrl.DrawCircle(new Vector2(fw - r, y + r), r, endColor);

            // Soft top sheen highlight
            ctrl.DrawLine(new Vector2(r, y + 1.5f), new Vector2(MathF.Max(r, fw - r), y + 1.5f), sheen, 1.5f, antialiased: true);
        };
        return ctrl;
    }

    /// <summary>
    /// Anti-aliased Pie / Donut Chart that fans open smoothly clockwise from 12 o'clock like a folding fan.
    /// </summary>
    public static Control MakePieChart(
        IReadOnlyList<(Color Color, double Value)> slices,
        string centerBig,
        string centerSub,
        float diameter = 148f,
        bool filledPie = false,
        float ringThickness = 22f,
        ChartAnimationScope? anim = null)
    {
        List<(Color Color, double Value)> valid = slices.Where(s => s.Value > 0).ToList();
        double total = valid.Sum(s => s.Value);

        // Pre-compute normalized angular intervals (starting at 0, offset by -PI/2 when drawing)
        float[] sliceStarts = new float[valid.Count];
        float[] sliceSweeps = new float[valid.Count];
        Color[] sliceCols = new Color[valid.Count];
        if (total > 0.0)
        {
            float cur = 0f;
            for (int i = 0; i < valid.Count; i++)
            {
                float sw = (float)(valid[i].Value / total) * MathF.Tau;
                sliceStarts[i] = cur;
                sliceSweeps[i] = sw;
                sliceCols[i] = valid[i].Color;
                cur += sw;
            }
        }

        Control ctrl = new Control
        {
            CustomMinimumSize = new Vector2(diameter, diameter),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        anim?.Register(ctrl);

        Color sep = new(0.055f, 0.074f, 0.125f, 0.95f);
        Color outerRim = new(1f, 1f, 1f, 0.16f);
        Color donutRim = new(1f, 1f, 1f, 0.10f);

        ctrl.Resized += () => ctrl.QueueRedraw();
        ctrl.Draw += () =>
        {
            Vector2 center = ctrl.Size * 0.5f;
            float outerR = MathF.Max(14f, MathF.Min(ctrl.Size.X, ctrl.Size.Y) * 0.5f - 4f);
            float prog = anim != null ? anim.Progress(0.04f, 0.72f) : 1f;
            float maxSweep = prog * MathF.Tau;
            const float startOffset = -MathF.PI * 0.5f;

            if (filledPie)
            {
                ctrl.DrawCircle(center, outerR, UiTheme.TrackBg);
                if (total > 0.0 && maxSweep > 0.005f)
                {
                    if (valid.Count == 1 && maxSweep >= MathF.Tau - 0.005f)
                    {
                        ctrl.DrawCircle(center, outerR, sliceCols[0]);
                    }
                    else
                    {
                        for (int i = 0; i < valid.Count; i++)
                        {
                            float sStart = sliceStarts[i];
                            if (sStart >= maxSweep)
                            {
                                break;
                            }
                            float drawn = Math.Clamp(maxSweep - sStart, 0f, sliceSweeps[i]);
                            if (drawn <= 0.004f)
                            {
                                continue;
                            }
                            int segs = Math.Max(6, (int)MathF.Ceiling(drawn * 20f));
                            Vector2[] poly = new Vector2[segs + 2];
                            poly[0] = center;
                            float a0 = startOffset + sStart;
                            for (int j = 0; j <= segs; j++)
                            {
                                float a = a0 + drawn * j / segs;
                                poly[j + 1] = center + new Vector2(MathF.Cos(a) * outerR, MathF.Sin(a) * outerR);
                            }
                            ctrl.DrawColoredPolygon(poly, sliceCols[i]);
                        }

                        // Divider lines for revealed slice boundaries
                        if (valid.Count > 1)
                        {
                            for (int i = 0; i < valid.Count; i++)
                            {
                                float sStart = sliceStarts[i];
                                if (sStart > maxSweep)
                                {
                                    break;
                                }
                                float ba = startOffset + sStart;
                                ctrl.DrawLine(center, center + new Vector2(MathF.Cos(ba) * (outerR + 1f), MathF.Sin(ba) * (outerR + 1f)), sep, 2.0f, antialiased: true);
                            }
                        }
                    }
                    ctrl.DrawArc(center, outerR, startOffset, startOffset + maxSweep, Math.Max(10, (int)(prog * 64f)), outerRim, 1.4f, antialiased: true);
                }
            }
            else
            {
                float r = MathF.Max(12f, outerR - ringThickness * 0.5f);
                ctrl.DrawArc(center, r, 0f, MathF.Tau, 64, UiTheme.TrackBg, ringThickness, antialiased: true);
                if (total > 0.0 && maxSweep > 0.005f)
                {
                    float gap = valid.Count > 1 ? 0.042f : 0f;
                    for (int i = 0; i < valid.Count; i++)
                    {
                        float sStart = sliceStarts[i];
                        if (sStart >= maxSweep)
                        {
                            break;
                        }
                        float avail = Math.Clamp(maxSweep - sStart, 0f, sliceSweeps[i]);
                        float drawSweep = MathF.Max(0.0f, avail - gap);
                        if (drawSweep <= 0.015f)
                        {
                            continue;
                        }
                        int pts = Math.Max(6, (int)(drawSweep * 18f));
                        float a0 = startOffset + sStart + gap * 0.5f;
                        ctrl.DrawArc(center, r, a0, a0 + drawSweep, pts, sliceCols[i], ringThickness, antialiased: true);
                    }
                }
                ctrl.DrawArc(center, r + ringThickness * 0.5f, 0f, MathF.Tau, 64, donutRim, 1f, antialiased: true);
            }
        };

        if (!filledPie && (!string.IsNullOrEmpty(centerBig) || !string.IsNullOrEmpty(centerSub)))
        {
            CenterContainer cc = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            cc.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            if (anim != null && !anim.Instant)
            {
                cc.Modulate = new Color(1f, 1f, 1f, 0f);
                anim.RegisterCenterFade(cc);
            }
            VBoxContainer stack = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
            stack.AddThemeConstantOverride("separation", 1);

            if (!string.IsNullOrEmpty(centerBig))
            {
                Label vl = new Label
                {
                    Text = centerBig,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                };
                vl.AddThemeColorOverride("font_color", UiTheme.TextLight);
                vl.AddThemeFontSizeOverride("font_size", 19);
                Font? bold = NameResolver.BoldFont ?? NameResolver.BodyFont;
                if (bold != null) vl.AddThemeFontOverride("font", bold);
                stack.AddChild(vl);
            }
            if (!string.IsNullOrEmpty(centerSub))
            {
                Label sl = new Label
                {
                    Text = centerSub,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                };
                sl.AddThemeColorOverride("font_color", UiTheme.TextMuted);
                sl.AddThemeFontSizeOverride("font_size", 11);
                if (NameResolver.BodyFont != null) sl.AddThemeFontOverride("font", NameResolver.BodyFont);
                stack.AddChild(sl);
            }
            cc.AddChild(stack);
            ctrl.AddChild(cc);
        }

        return ctrl;
    }

    /// <summary>
    /// Multi-series anti-aliased line chart that draws smoothly from left to right with glowing tip and popping data dots.
    /// </summary>
    public static Control MakeLineChart(
        IReadOnlyList<LineSeries> seriesList,
        IReadOnlyList<string> xLabels,
        double yMin,
        double yMax,
        IReadOnlyList<(double Value, string Label)> yGuides,
        float height = 148f,
        ChartAnimationScope? anim = null)
    {
        Control ctrl = new Control
        {
            CustomMinimumSize = new Vector2(220f, height),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        anim?.Register(ctrl);

        // Cached layout geometry recomputed only when ctrl.Size changes
        Vector2 lastSize = new(-1f, -1f);
        Vector2[][] cachedPts = Array.Empty<Vector2[]>();
        Vector2[] quadPts = new Vector2[4];
        Color gridCol = new(0.76f, 0.85f, 0.98f, 0.13f);
        Color halo = new(0.055f, 0.074f, 0.125f, 1f);

        ctrl.Resized += () => ctrl.QueueRedraw();
        ctrl.Draw += () =>
        {
            const float padL = 44f;
            const float padR = 16f;
            const float padT = 14f;
            const float padB = 22f;
            float w = MathF.Max(20f, ctrl.Size.X - padL - padR);
            float h = MathF.Max(20f, ctrl.Size.Y - padT - padB);
            double span = Math.Max(1e-6, yMax - yMin);
            float baseY = padT + h;

            if (ctrl.Size != lastSize || cachedPts.Length != seriesList.Count)
            {
                lastSize = ctrl.Size;
                cachedPts = new Vector2[seriesList.Count][];
                for (int si = 0; si < seriesList.Count; si++)
                {
                    var s = seriesList[si];
                    int n = s.Points.Count;
                    Vector2[] arr = new Vector2[n];
                    for (int i = 0; i < n; i++)
                    {
                        float px = n == 1 ? padL + w * 0.5f : padL + (w * i) / (n - 1);
                        float normY = Math.Clamp((float)((s.Points[i].Value - yMin) / span), 0f, 1f);
                        float py = padT + h * (1f - normY);
                        arr[i] = new Vector2(px, py);
                    }
                    cachedPts[si] = arr;
                }
            }

            Font? font = NameResolver.BodyFont;

            // Y-axis guide lines & labels
            foreach (var (val, lbl) in yGuides)
            {
                float t = Math.Clamp((float)((val - yMin) / span), 0f, 1f);
                float gy = padT + h * (1f - t);
                ctrl.DrawLine(new Vector2(padL, gy), new Vector2(padL + w, gy), gridCol, 1f, antialiased: true);
                if (font != null && !string.IsNullOrEmpty(lbl))
                {
                    ctrl.DrawString(font, new Vector2(0f, gy + 4f), lbl, HorizontalAlignment.Right, padL - 8f, 10, UiTheme.TextMuted);
                }
            }

            // X-axis sparse labels (first, middle, last)
            if (font != null && xLabels.Count > 0)
            {
                int[] indices = xLabels.Count == 1
                    ? new[] { 0 }
                    : xLabels.Count <= 3
                        ? Enumerable.Range(0, xLabels.Count).ToArray()
                        : new[] { 0, xLabels.Count / 2, xLabels.Count - 1 };
                foreach (int xi in indices)
                {
                    float px = xLabels.Count == 1 ? padL + w * 0.5f : padL + (w * xi) / (xLabels.Count - 1);
                    float boxX = Math.Clamp(px - 28f, padL - 8f, padL + w - 48f);
                    ctrl.DrawString(font, new Vector2(boxX, ctrl.Size.Y - 5f), xLabels[xi], HorizontalAlignment.Center, 56f, 10, UiTheme.TextMuted);
                }
            }

            float prog = anim != null ? anim.Progress(0.06f, 0.78f) : 1f;

            for (int si = 0; si < seriesList.Count; si++)
            {
                LineSeries s = seriesList[si];
                Vector2[] pts = cachedPts[si];
                int n = pts.Length;
                if (n == 0)
                {
                    continue;
                }

                float dotR = n > 24 ? 3.2f : 4.2f;
                if (n == 1)
                {
                    float scale = ChartAnimationScope.EaseOutBack(Math.Clamp(prog * 2f, 0f, 1f));
                    Color dc = s.Points[0].PointColor ?? s.Color;
                    ctrl.DrawCircle(pts[0], (dotR + 1.4f) * scale, halo);
                    ctrl.DrawCircle(pts[0], dotR * scale, dc);
                    continue;
                }

                float fIdx = prog * (n - 1);
                int full = Math.Min(n - 1, (int)MathF.Floor(fIdx));
                float frac = fIdx - full;
                Vector2 tip = full < n - 1 ? pts[full].Lerp(pts[full + 1], frac) : pts[n - 1];

                // Translucent gradient area fill up to current tip
                if (s.FillArea && fIdx > 0.001f)
                {
                    Color top = new(s.Color.R, s.Color.G, s.Color.B, 0.20f);
                    Color bot = new(s.Color.R, s.Color.G, s.Color.B, 0.01f);
                    Color[] qCols = { top, top, bot, bot };
                    for (int i = 0; i < full; i++)
                    {
                        quadPts[0] = pts[i];
                        quadPts[1] = pts[i + 1];
                        quadPts[2] = new Vector2(pts[i + 1].X, baseY);
                        quadPts[3] = new Vector2(pts[i].X, baseY);
                        ctrl.DrawPolygon(quadPts, qCols);
                    }
                    if (full < n - 1 && frac > 0.005f)
                    {
                        quadPts[0] = pts[full];
                        quadPts[1] = tip;
                        quadPts[2] = new Vector2(tip.X, baseY);
                        quadPts[3] = new Vector2(pts[full].X, baseY);
                        ctrl.DrawPolygon(quadPts, qCols);
                    }
                }

                // Progressive polyline from pts[0] .. pts[full] .. tip
                Color lineCol = new(s.Color.R, s.Color.G, s.Color.B, 0.92f);
                if (prog >= 0.999f)
                {
                    ctrl.DrawPolyline(pts, lineCol, 2.4f, antialiased: true);
                }
                else if (fIdx > 0.001f)
                {
                    int len = full + 2;
                    Vector2[] partial = new Vector2[len];
                    Array.Copy(pts, 0, partial, 0, full + 1);
                    partial[full + 1] = tip;
                    ctrl.DrawPolyline(partial, lineCol, 2.4f, antialiased: true);
                }

                // Popping data point markers for reached nodes
                for (int i = 0; i <= full; i++)
                {
                    float pop = prog >= 0.999f ? 1f : ChartAnimationScope.EaseOutBack(Math.Clamp((fIdx - i) * 3.0f + 0.25f, 0f, 1f));
                    float rr = dotR * pop;
                    if (rr <= 0.3f)
                    {
                        continue;
                    }
                    Color dc = s.Points[i].PointColor ?? s.Color;
                    ctrl.DrawCircle(pts[i], rr + 1.4f, halo);
                    ctrl.DrawCircle(pts[i], rr, dc);
                }

                // Subtle glowing leading spark while actively drawing
                if (prog > 0.01f && prog < 0.995f)
                {
                    ctrl.DrawCircle(tip, 7.5f, new Color(s.Color.R, s.Color.G, s.Color.B, 0.28f));
                    ctrl.DrawCircle(tip, 3.6f, new Color(1f, 1f, 1f, 0.92f));
                }
            }
        };
        return ctrl;
    }

    /// <summary>
    /// Minimalist anti-aliased vector glyph for STS2 map room types.
    /// </summary>
    public static Control MakeRoomIcon(string roomType, Color color, float size = 18f)
    {
        string rt = (roomType ?? "").Trim().ToLowerInvariant();
        Control ctrl = new Control
        {
            CustomMinimumSize = new Vector2(size, size),
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ctrl.Resized += () => ctrl.QueueRedraw();
        ctrl.Draw += () =>
        {
            Vector2 c = ctrl.Size * 0.5f;
            float r = MathF.Min(ctrl.Size.X, ctrl.Size.Y) * 0.39f;
            switch (rt)
            {
                case "monster":
                    ctrl.DrawColoredPolygon(new[] { c + new Vector2(0, -r), c + new Vector2(r, 0), c + new Vector2(0, r), c + new Vector2(-r, 0) }, color);
                    break;
                case "elite":
                    ctrl.DrawColoredPolygon(new[]
                    {
                        c + new Vector2(-r, r * 0.7f),
                        c + new Vector2(-r, -r * 0.5f),
                        c + new Vector2(-r * 0.35f, 0f),
                        c + new Vector2(0, -r * 0.9f),
                        c + new Vector2(r * 0.35f, 0f),
                        c + new Vector2(r, -r * 0.5f),
                        c + new Vector2(r, r * 0.7f),
                    }, color);
                    break;
                case "boss":
                    Vector2[] pts = new Vector2[10];
                    for (int i = 0; i < 10; i++)
                    {
                        float a = -MathF.PI * 0.5f + i * MathF.Tau / 10f;
                        float rad = (i % 2 == 0) ? r * 1.12f : r * 0.48f;
                        pts[i] = c + new Vector2(MathF.Cos(a) * rad, MathF.Sin(a) * rad);
                    }
                    ctrl.DrawColoredPolygon(pts, color);
                    break;
                case "restsite":
                case "rest_site":
                    ctrl.DrawColoredPolygon(new[]
                    {
                        c + new Vector2(0, -r * 1.05f),
                        c + new Vector2(r * 0.78f, r * 0.1f),
                        c + new Vector2(r * 0.45f, r * 0.85f),
                        c + new Vector2(-r * 0.45f, r * 0.85f),
                        c + new Vector2(-r * 0.78f, r * 0.1f),
                    }, color);
                    break;
                case "shop":
                    ctrl.DrawCircle(c, r * 0.88f, color);
                    ctrl.DrawCircle(c, r * 0.40f, UiTheme.CardBg);
                    break;
                case "treasure":
                    ctrl.DrawRect(new Rect2(c.X - r, c.Y - r * 0.65f, r * 2f, r * 1.4f), color, filled: true);
                    ctrl.DrawRect(new Rect2(c.X - r * 0.22f, c.Y - r * 0.18f, r * 0.44f, r * 0.44f), UiTheme.CardBg, filled: true);
                    break;
                default:
                    ctrl.DrawArc(c, r * 0.88f, 0f, MathF.Tau, 24, color, 1.8f, antialiased: true);
                    Font? font = NameResolver.BoldFont ?? NameResolver.BodyFont;
                    if (font != null)
                    {
                        ctrl.DrawString(font, new Vector2(c.X - 4f, c.Y + 4.5f), "?", HorizontalAlignment.Center, -1f, 11, color);
                    }
                    break;
            }
        };
        return ctrl;
    }

    private static void DrawPill(Control ctrl, float x, float y, float w, float h, float r, Color c)
    {
        float cr = MathF.Min(r, w * 0.5f);
        if (w > cr * 2f)
        {
            ctrl.DrawRect(new Rect2(x + cr, y, w - cr * 2f, h), c, filled: true);
        }
        ctrl.DrawCircle(new Vector2(x + cr, y + cr), cr, c);
        ctrl.DrawCircle(new Vector2(x + w - cr, y + cr), cr, c);
    }
}
