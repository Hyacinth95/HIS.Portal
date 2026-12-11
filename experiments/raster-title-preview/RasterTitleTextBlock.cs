using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HIS.Portal.Host.Shell;

/// <summary>
/// Narrow A1 preview: a real TextBlock whose own TextLayout is cached at 2x
/// and drawn at 1x only when every eligibility condition is proven at runtime.
/// The default is native base.RenderTextLayout; the environment opt-in is
/// process-local and is never a user setting.
/// </summary>
internal sealed class RasterTitleTextBlock : TextBlock
{
    private static readonly Color SupportedForeground = Color.Parse("#182322");

    private readonly List<AvaloniaObject> _observedAncestors = new();
    private TopLevel? _topLevel;
    private WriteableBitmap? _cache;
    private string _cacheKey = "";
    private TextLayout? _cachedLayout;
    private bool _subscribed;

    public int CacheBuilds { get; private set; }
    public int CacheCreated { get; private set; }
    public int CacheDisposed { get; private set; }
    public int RtbCreated { get; private set; }
    public int RtbDisposed { get; private set; }
    public int TempCreated { get; private set; }
    public int TempDisposed { get; private set; }
    public int LiveCache { get; private set; }
    public double LastBuildMs { get; private set; }
    public string? LastDisposeReason { get; private set; }
    public int RedrawCount { get; private set; }
    public string? LastEligibility { get; private set; }
    public List<string> ResourceLog { get; } = new();

    // Preserve TextBlock's style key so existing TextBlock.CardTitle and
    // inherited TextBlock selectors continue to apply unchanged.
    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override void RenderTextLayout(DrawingContext context, Point origin)
    {
        RedrawCount++;
        if (!RasterTitleRuntime.Enabled)
        {
            DisposeCache("disabled");
            base.RenderTextLayout(context, origin);
            return;
        }

        var eligibility = Evaluate();
        LastEligibility = eligibility.Reason;
        if (!eligibility.Ok)
        {
            DisposeCache("ineligible:" + eligibility.Reason);
            base.RenderTextLayout(context, origin);
            return;
        }

        var cache = EnsureCache(eligibility);
        if (cache is null)
        {
            base.RenderTextLayout(context, origin);
            return;
        }
        context.DrawImage(cache, new Rect(origin, new Size(Bounds.Width, Bounds.Height)));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RasterTitleRuntime.Changed += OnRuntimeChanged;
        RefreshAncestorSubscriptions();
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null) _topLevel.ScalingChanged += OnScalingChanged;
        _subscribed = true;
        Record("attach", "visual tree; eligibility will be evaluated on render");
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_subscribed)
        {
            RasterTitleRuntime.Changed -= OnRuntimeChanged;
            if (_topLevel is not null) _topLevel.ScalingChanged -= OnScalingChanged;
            foreach (var a in _observedAncestors) a.PropertyChanged -= OnAncestorPropertyChanged;
            _observedAncestors.Clear();
            _topLevel = null;
            _subscribed = false;
        }
        base.OnDetachedFromVisualTree(e);
        DisposeCache("detached");
    }

    private void OnRuntimeChanged()
    {
        if (!RasterTitleRuntime.Enabled) DisposeCache("runtime-off");
        InvalidateVisual();
    }

    private void OnScalingChanged(object? sender, EventArgs e)
    {
        DisposeCache("scaling-changed");
        InvalidateVisual();
    }

    private void RefreshAncestorSubscriptions()
    {
        foreach (var a in _observedAncestors) a.PropertyChanged -= OnAncestorPropertyChanged;
        _observedAncestors.Clear();
        Control? p = Parent as Control;
        while (p is not null)
        {
            p.PropertyChanged += OnAncestorPropertyChanged;
            _observedAncestors.Add(p);
            p = p.Parent as Control;
        }
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // Only properties that can change the proven white-background chain.
        // Ordinary ancestor layout/measure changes do not alter the proof.
        if (e.Property != Border.BackgroundProperty
            && e.Property != Visual.OpacityProperty
            && e.Property != Visual.EffectProperty
            && e.Property != Visual.RenderTransformProperty
            && e.Property != Visual.IsVisibleProperty)
            return;
        DisposeCache("ancestor-changed");
        InvalidateVisual();
    }

    private Eligibility Evaluate()
    {
        if (!RasterTitleRuntime.Enabled) return new(false, "runtime-off");
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return new(false, "no-toplevel");
        var effectiveScale = RasterTitleRuntime.TestScalingOverride ?? top.RenderScaling;
        if (Math.Abs(effectiveScale - 1.0) > 0.001) return new(false, "render-scaling");
        if (Text is not ("平台工作区" or "运行诊断")) return new(false, "text-scope");
        if (Math.Abs(FontSize - 14.0) > 0.001) return new(false, "font-size");
        if (FontWeight != FontWeight.Bold) return new(false, "font-weight");
        if (FontStyle != FontStyle.Normal) return new(false, "font-style");
        if (FontStretch != FontStretch.Normal) return new(false, "font-stretch");
        if (Math.Abs(LineHeight - 20.3) > 0.001) return new(false, "line-height");
        var supportedWidth = Text == "平台工作区" ? 70.0 : 56.0;
        if (Math.Abs(Bounds.Width - supportedWidth) > 0.01 || Math.Abs(Bounds.Height - 21.0) > 0.01)
            return new(false, "bounds");
        if (Opacity < 0.999 || !IsVisible) return new(false, "control-opacity-or-visibility");
        if (Focusable) return new(false, "interactive");
        var family = FontFamily?.ToString() ?? "";
        if (!family.Contains("Segoe UI Variable Text", StringComparison.Ordinal)
            || !family.Contains("Microsoft YaHei UI", StringComparison.Ordinal))
            return new(false, "font-family");
        if (Foreground is not SolidColorBrush fg
            || fg.Color != SupportedForeground
            || fg.Opacity < 0.999)
            return new(false, "foreground");

        // Full ancestor chain: before the first opaque white drawing surface,
        // every Panel/Grid/Border/Control background must be opaque white; no
        // non-white/complex/unknown layer may sit between title and that surface.
        // Above the white surface ordinary backgrounds are covered, but every
        // ancestor still participates in opacity/mask/effect/transform/visibility.
        var whiteFound = false;
        Control? v = this;
        while (v is not null)
        {
            if (!v.IsVisible) return new(false, "ancestor-visibility");
            if (v.Opacity < 0.999) return new(false, "ancestor-opacity");
            if (v.OpacityMask is not null) return new(false, "ancestor-opacity-mask");
            if (v.Effect is not null) return new(false, "ancestor-effect");
            if (!IsIdentityTransform(v.RenderTransform)) return new(false, "ancestor-transform");
            if (!IsKnownAncestor(v)) return new(false, "unknown-ancestor");
            var background = BackgroundOf(v);
            if (!whiteFound && background is not null)
            {
                if (background is not SolidColorBrush bg
                    || bg.Color.A != 255
                    || bg.Opacity < 0.999
                    || bg.Color != Colors.White)
                    return new(false, "ancestor-background");
                whiteFound = true;
            }
            v = v.Parent as Control;
        }
        if (!whiteFound) return new(false, "no-white-background");
        if (TextLayout is null) return new(false, "no-layout");
        if (Math.Abs(TextLayout.Height - 20.3) > 0.01 || Math.Abs(TextLayout.Width - supportedWidth) > 0.01)
            return new(false, "layout-bounds");
        if (!HasSupportedGlyphFace(TextLayout)) return new(false, "glyph-face");
        return new(true, "eligible");
    }

    private static IBrush? BackgroundOf(Control control) => control switch
    {
        Border border => border.Background,
        Panel panel => panel.Background,
        TemplatedControl templated => templated.Background,
        _ => null,
    };

    private static bool IsKnownAncestor(Control control) =>
        control is Border or Panel or ContentPresenter or ContentControl or UserControl
            or TemplatedControl or ScrollViewer or Window or TextBlock or RasterTitleTextBlock;

    private static bool IsIdentityTransform(ITransform? transform)
    {
        if (transform is null) return true;
        var m = transform.Value;
        return m.M11 == 1 && m.M12 == 0 && m.M21 == 0 && m.M22 == 1 && m.M31 == 0 && m.M32 == 0;
    }

    private static bool HasSupportedGlyphFace(TextLayout layout)
    {
        var found = false;
        foreach (var line in layout.TextLines)
        {
            foreach (var run in line.TextRuns)
            {
                if (run is not ShapedTextRun shaped || shaped.GlyphRun is not { } glyphRun) continue;
                var face = glyphRun.GlyphTypeface;
                if (!string.Equals(face.FamilyName, "Microsoft YaHei UI", StringComparison.Ordinal)) return false;
                if (face.Weight != FontWeight.Bold) return false;
                if (face.FontSimulations != FontSimulations.None) return false;
                found = true;
            }
        }
        return found;
    }

    private WriteableBitmap? EnsureCache(Eligibility eligibility)
    {
        var layout = TextLayout;
        if (layout is null || Bounds.Width <= 0 || Bounds.Height <= 0) return null;
        var key = BuildKey(layout, eligibility);
        if (_cache is not null && key == _cacheKey && ReferenceEquals(_cachedLayout, layout)) return _cache;

        var sw = Stopwatch.StartNew();
        var w = Math.Max(1, (int)Math.Ceiling(Bounds.Width));
        var h = Math.Max(1, (int)Math.Ceiling(Bounds.Height));
        WriteableBitmap? next = null;
        var rtb = new RenderTargetBitmap(new PixelSize(w * 2, h * 2), new Vector(96, 96));
        RtbCreated++;
        Record("create", $"RenderTargetBitmap {w * 2}x{h * 2}");
        try
        {
            using (var dc = rtb.CreateDrawingContext())
            {
                dc.FillRectangle(Brushes.White, new Rect(0, 0, w * 2, h * 2));
                using (dc.PushTransform(Matrix.CreateScale(2, 2)))
                    layout.Draw(dc, new Point(0, 0));
            }
            next = DownsampleBilinear(rtb, w, h);
        }
        catch (Exception ex)
        {
            Record("build-failed", ex.GetType().Name + ": " + ex.Message);
            return null;
        }
        finally
        {
            rtb.Dispose();
            RtbDisposed++;
            Record("dispose", "RenderTargetBitmap");
        }

        var old = _cache;
        _cache = next;
        _cacheKey = key;
        _cachedLayout = layout;
        CacheCreated++;
        CacheBuilds++;
        LiveCache = 1;
        LastBuildMs = sw.Elapsed.TotalMilliseconds;
        Record("create", $"final WriteableBitmap {w}x{h}");
        if (old is not null)
        {
            old.Dispose();
            CacheDisposed++;
            LastDisposeReason = "replaced";
            Record("dispose", "old final WriteableBitmap reason=replaced");
        }
        return _cache;
    }

    private string BuildKey(TextLayout layout, Eligibility eligibility)
    {
        var sb = new System.Text.StringBuilder(320);
        void Add(string name, string? value)
        {
            value ??= "";
            sb.Append(name).Append('=').Append(value.Length).Append(':').Append(value).Append('\u001f');
        }
        Add("text", Text);
        Add("family", FontFamily?.ToString());
        Add("size", FontSize.ToString(CultureInfo.InvariantCulture));
        Add("style", FontStyle.ToString());
        Add("weight", FontWeight.ToString());
        Add("stretch", FontStretch.ToString());
        Add("lineHeight", LineHeight.ToString(CultureInfo.InvariantCulture));
        Add("letterSpacing", LetterSpacing.ToString(CultureInfo.InvariantCulture));
        Add("alignment", TextAlignment.ToString());
        Add("wrapping", TextWrapping.ToString());
        Add("trimming", TextTrimming.ToString());
        Add("flow", FlowDirection.ToString());
        Add("padding", Padding.ToString());
        Add("fontFeatures", FontFeatures?.ToString());
        Add("foreground", (Foreground as SolidColorBrush)?.Color.ToString());
        Add("bounds", Bounds.Width.ToString("R", CultureInfo.InvariantCulture) + "x" + Bounds.Height.ToString("R", CultureInfo.InvariantCulture));
        Add("scale", (RasterTitleRuntime.TestScalingOverride ?? TopLevel.GetTopLevel(this)?.RenderScaling ?? 0).ToString("R", CultureInfo.InvariantCulture));
        Add("background", eligibility.Reason);
        Add("layout", RuntimeHelpers.GetHashCode(layout).ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }

    public void DisposeCache(string reason)
    {
        var cache = _cache;
        _cache = null;
        _cacheKey = "";
        _cachedLayout = null;
        if (cache is null)
        {
            LiveCache = 0;
            return;
        }
        cache.Dispose();
        CacheDisposed++;
        LiveCache = 0;
        LastDisposeReason = reason;
        Record("dispose", $"final WriteableBitmap reason={reason}");
    }

    private WriteableBitmap DownsampleBilinear(RenderTargetBitmap src, int dw, int dh)
    {
        var sw = dw * 2;
        var sh = dh * 2;
        byte[] bytes;
        int stride;
        TempCreated++;
        Record("create", $"temporary WriteableBitmap {sw}x{sh}");
        using (var srcBuffer = new WriteableBitmap(new PixelSize(sw, sh), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul))
        {
            using (var fb = srcBuffer.Lock())
            {
                src.CopyPixels(fb);
                stride = fb.RowBytes;
                bytes = new byte[stride * sh];
                Marshal.Copy(fb.Address, bytes, 0, bytes.Length);
            }
        }
        TempDisposed++;
        Record("dispose", "temporary WriteableBitmap");

        var xw = Weights(dw, sw);
        var yw = Weights(dh, sh);
        var dst = new WriteableBitmap(new PixelSize(dw, dh), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        try
        {
            var output = new byte[dw * dh * 4];
            for (var y = 0; y < dh; y++)
            {
                for (var x = 0; x < dw; x++)
                {
                    float b = 0, g = 0, r = 0;
                    float total = 0;
                    var (ys, yws) = yw[y];
                    var (xs, xws) = xw[x];
                    for (var yi = 0; yi < ys.Length; yi++)
                    {
                        for (var xi = 0; xi < xs.Length; xi++)
                        {
                            var p = ys[yi] * stride + xs[xi] * 4;
                            var wt = (float)(xws[xi] * yws[yi]);
                            b += bytes[p] * wt;
                            g += bytes[p + 1] * wt;
                            r += bytes[p + 2] * wt;
                            total += wt;
                        }
                    }
                    var q = (y * dw + x) * 4;
                    output[q] = (byte)Math.Clamp(b / total, 0, 255);
                    output[q + 1] = (byte)Math.Clamp(g / total, 0, 255);
                    output[q + 2] = (byte)Math.Clamp(r / total, 0, 255);
                    output[q + 3] = 255;
                }
            }
            using (var fb = dst.Lock())
                Marshal.Copy(output, 0, fb.Address, output.Length);
            return dst;
        }
        catch
        {
            dst.Dispose();
            throw;
        }
    }

    private static List<(int[], double[])> Weights(int dst, int src)
    {
        var result = new List<(int[], double[])>(dst);
        const double support = 2.0;
        for (var d = 0; d < dst; d++)
        {
            var center = (d + 0.5) * 2.0 - 0.5;
            var lo = (int)Math.Floor(center - support);
            var hi = (int)Math.Ceiling(center + support);
            var idx = new List<int>();
            var wt = new List<double>();
            for (var i = lo; i <= hi; i++)
            {
                var clamped = Math.Clamp(i, 0, src - 1);
                var w = Math.Max(0, 1 - Math.Abs((i - center) / support));
                if (w <= 0) continue;
                idx.Add(clamped);
                wt.Add(w);
            }
            var sum = wt.Sum();
            result.Add((idx.ToArray(), wt.Select(x => x / sum).ToArray()));
        }
        return result;
    }

    private object[] Ancestry()
    {
        var rows = new List<object>();
        Control? v = this;
        while (v is not null)
        {
            var bg = BackgroundOf(v);
            rows.Add(new { type = v.GetType().Name, background = bg?.ToString(), opacity = v.Opacity,
                opacityMask = v.OpacityMask?.ToString(), effect = v.Effect?.GetType().Name,
                transform = v.RenderTransform is null ? null : v.RenderTransform.Value.ToString(), visible = v.IsVisible });
            v = v.Parent as Control;
        }
        return rows.ToArray();
    }

    private void Record(string action, string detail)
    {
        if (ResourceLog.Count >= 64) ResourceLog.RemoveAt(0);
        ResourceLog.Add($"{DateTimeOffset.Now:O} {action} {detail}");
    }

    internal object Snapshot()
    {
        var layout = TextLayout;
        var lines = new List<object>();
        var runs = new List<object>();
        if (layout is not null)
        {
            for (var li = 0; li < layout.TextLines.Count; li++)
            {
                var line = layout.TextLines[li];
                lines.Add(new { index = li, baseline = line.Baseline, width = line.Width, height = line.Height });
                var offset = 0;
                foreach (var run in line.TextRuns)
                {
                    var start = offset;
                    offset += run.Length;
                    if (run is ShapedTextRun shaped && shaped.GlyphRun is { } glyphRun)
                    {
                        var glyph = glyphRun.GlyphTypeface;
                        runs.Add(new
                        {
                            line = li, rangeStart = start, rangeEnd = start + run.Length,
                            text = glyphRun.Characters.ToString(),
                            family = glyph.FamilyName,
                            face = glyph.FaceNames.Values.FirstOrDefault(),
                            weight = glyph.Weight.ToString(),
                            simulations = glyph.FontSimulations.ToString(),
                        });
                    }
                }
            }
        }
        return new
        {
            name = Name,
            automationName = Avalonia.Automation.AutomationProperties.GetName(this),
            automationId = Avalonia.Automation.AutomationProperties.GetAutomationId(this),
            text = Text,
            classes = string.Join(",", Classes),
            styleKey = StyleKeyOverride.Name,
            bounds = new { width = Bounds.Width, height = Bounds.Height },
            layoutWidth = layout?.Width,
            layoutHeight = layout?.Height,
            layoutBaseline = layout?.Baseline,
            lineCount = layout?.TextLines.Count,
            lines,
            runs,
            eligibility = LastEligibility,
            ancestry = Ancestry(),
            cacheBuilds = CacheBuilds,
            cacheCreated = CacheCreated,
            cacheDisposed = CacheDisposed,
            rtbCreated = RtbCreated,
            rtbDisposed = RtbDisposed,
            tempCreated = TempCreated,
            tempDisposed = TempDisposed,
            liveCache = LiveCache,
            lastBuildMs = LastBuildMs,
            lastDisposeReason = LastDisposeReason,
            redrawCount = RedrawCount,
            resourceLog = ResourceLog.ToArray(),
        };
    }
}

internal readonly record struct Eligibility(bool Ok, string Reason);

internal static class RasterTitleRuntime
{
    private static readonly bool InitialEnabled =
        string.Equals(Environment.GetEnvironmentVariable("HIS_PORTAL_RASTER_TITLES"), "1", StringComparison.Ordinal);

    public static bool Enabled { get; private set; } = InitialEnabled;
    public static event Action? Changed;
    public static string? DiagnosticsDirectory { get; set; }
    private static double? _testScalingOverride;
    public static double? TestScalingOverride => _testScalingOverride;
    public static void SetTestScalingOverride(double? value)
    {
        if (_testScalingOverride == value) return;
        _testScalingOverride = value;
        Changed?.Invoke();
    }

    public static void SetEnabled(bool enabled)
    {
        if (Enabled == enabled) return;
        Enabled = enabled;
        Log("runtime", enabled ? "enabled" : "disabled");
        Changed?.Invoke();
    }

    public static void Log(string reason, string detail)
    {
        if (string.IsNullOrWhiteSpace(DiagnosticsDirectory)) return;
        try
        {
            Directory.CreateDirectory(DiagnosticsDirectory);
            var row = new { at = DateTimeOffset.Now.ToString("O"), reason, detail };
            File.AppendAllText(Path.Combine(DiagnosticsDirectory, "raster-title-events.jsonl"),
                JsonSerializer.Serialize(row, JsonOptions) + Environment.NewLine);
        }
        catch { }
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}








