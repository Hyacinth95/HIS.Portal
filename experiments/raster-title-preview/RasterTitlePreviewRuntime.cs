using System.Text.Encodings.Web;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace HIS.Portal.Host.Shell;

/// <summary>
/// Test-only process-local driver. It is never attached unless the preview
/// script sets HIS_PORTAL_RASTER_TITLE_CYCLE/PROBE for this child process.
/// No user page, menu, command, or persistent setting is added.
/// </summary>
internal static class RasterTitlePreviewRuntime
{
    private static readonly List<RasterTitleTextBlock> Controls = new();
    private static readonly Dictionary<Border, IBrush?> OriginalBackgrounds = new();
    private static readonly Dictionary<RasterTitleTextBlock, Border> BackgroundTargets = new();
    private static readonly List<(RasterTitleTextBlock Control, Panel Parent, int Index)> Detached = new();
    private static readonly Dictionary<RasterTitleTextBlock, (double Width, double Height)> _bounds = new();
    private static Window? _window;
    private static DispatcherTimer? _timer;
    private static int _step;
    private static string _stage = "startup";

    public static void Attach(Window window, string? diagnosticsDirectory)
    {
        if (window is null) return;
        var cycle = string.Equals(Environment.GetEnvironmentVariable("HIS_PORTAL_RASTER_TITLE_CYCLE"), "1", StringComparison.Ordinal);
        var probe = string.Equals(Environment.GetEnvironmentVariable("HIS_PORTAL_RASTER_PROBE"), "1", StringComparison.Ordinal);
        if (!cycle && !probe) return;
        _window = window;
        RasterTitleRuntime.DiagnosticsDirectory = diagnosticsDirectory;
        RasterTitleRuntime.Log("attach", $"cycle={cycle}; probe={probe}");
        window.Opened += (_, _) => Start(cycle);
        window.Closing += (_, _) => Close();
    }

    private static void Start(bool cycle)
    {
        DispatcherTimer.RunOnce(() =>
        {
            var root = (Visual)_window!;
            Controls.Clear();
            Controls.AddRange(root.GetVisualDescendants().OfType<RasterTitleTextBlock>());
            RasterTitleRuntime.Log("discover", $"controls={Controls.Count}");
            Probe("discovered");
            if (!cycle) return;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
            _timer.Tick += (_, _) => Advance();
            _timer.Start();
        }, TimeSpan.FromMilliseconds(1500));
    }

    private static void Advance()
    {
        _step++;
        switch (_step)
        {
            case 1:
                _stage = "enabled";
                RasterTitleRuntime.SetEnabled(true);
                break;
            case 2:
                _stage = "panel-gray";
                SetPanelBackground(new SolidColorBrush(Color.Parse("#E6ECEA")));
                break;
            case 3:
                _stage = "panel-gradient";
                SetPanelBackground(new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                    GradientStops = new GradientStops
                    {
                        new GradientStop(Color.Parse("#E6ECEA"), 0),
                        new GradientStop(Colors.White, 1),
                    },
                });
                break;
            case 4:
                _stage = "panel-clear";
                SetPanelBackground(null);
                break;
            case 5:
                _stage = "ancestor-opacity";
                SetAboveWhite(c => c.Opacity = 0.5);
                break;
            case 6:
                _stage = "opacity-clear";
                SetAboveWhite(c => c.Opacity = 1.0);
                break;
            case 7:
                _stage = "ancestor-effect";
                SetAboveWhite(c => c.Effect = new BlurEffect { Radius = 4 });
                break;
            case 8:
                _stage = "effect-clear";
                SetAboveWhite(c => c.Effect = null);
                break;
            case 9:
                _stage = "ancestor-transform";
                SetAboveWhite(c => c.RenderTransform = new ScaleTransform(1.1, 1.1));
                break;
            case 10:
                _stage = "transform-clear";
                SetAboveWhite(c => c.RenderTransform = null);
                break;
            case 11:
                _stage = "bounds-oversize";
                SetBoundsOversize(true);
                break;
            case 12:
                _stage = "bounds-restore";
                SetBoundsOversize(false);
                break;
            case 13:
                _stage = "scaling-2x-test";
                RasterTitleRuntime.SetTestScalingOverride(2.0);
                break;
            case 14:
                _stage = "scaling-restore";
                RasterTitleRuntime.SetTestScalingOverride(null);
                break;
            case 15:
                _stage = "detached";
                DetachTitles();
                break;
            case 16:
                _stage = "reattached";
                ReattachTitles();
                break;
            case 17:
                _stage = "disabled";
                RasterTitleRuntime.SetEnabled(false);
                break;
            case 18:
                _stage = "re-enabled";
                RasterTitleRuntime.SetEnabled(true);
                break;
            case 19:
                _stage = "final-disabled";
                RasterTitleRuntime.SetEnabled(false);
                Probe(_stage);
                _timer?.Stop();
                WriteSummary();
                return;
        }
        RasterTitleRuntime.Log("stage", _stage);
        DispatcherTimer.RunOnce(() => Probe(_stage), TimeSpan.FromMilliseconds(450));
    }

    private static void SetPanelBackground(IBrush? brush)
    {
        foreach (var control in Controls)
        {
            if (control.Parent is not Panel panel) continue;
            panel.Background = brush;
        }
    }

    private static void SetAboveWhite(Action<Control> change)
    {
        var seen = new HashSet<Control>();
        foreach (var control in Controls)
        {
            var white = FindWhiteAncestor(control);
            var above = white?.Parent as Control;
            if (above is not null && seen.Add(above)) change(above);
        }
    }

    private static void SetBoundsOversize(bool oversize)
    {
        foreach (var control in Controls)
        {
            if (oversize)
            {
                if (!_bounds.ContainsKey(control)) _bounds[control] = (control.Width, control.Height);
                control.Width = 84;
                control.Height = 24;
            }
            else if (_bounds.TryGetValue(control, out var size))
            {
                control.Width = size.Width;
                control.Height = size.Height;
                _bounds.Remove(control);
            }
        }
    }
    private static Border? FindWhiteAncestor(RasterTitleTextBlock control)
    {
        Control? v = control.Parent as Control;
        while (v is not null)
        {
            if (v is Border border && border.Background is SolidColorBrush s
                && s.Color.A == 255 && s.Color == Colors.White && s.Opacity >= 0.999)
                return border;
            v = v.Parent as Control;
        }
        return null;
    }

    private static void DetachTitles()
    {
        Detached.Clear();
        foreach (var control in Controls)
        {
            if (control.Parent is not Panel parent) continue;
            var index = parent.Children.IndexOf(control);
            if (index < 0) continue;
            parent.Children.Remove(control);
            Detached.Add((control, parent, index));
        }
        RasterTitleRuntime.Log("detach", $"controls={Detached.Count}");
    }

    private static void ReattachTitles()
    {
        foreach (var (control, parent, index) in Detached)
        {
            if (parent.Children.Contains(control)) continue;
            parent.Children.Insert(Math.Clamp(index, 0, parent.Children.Count), control);
        }
        RasterTitleRuntime.Log("reattach", $"controls={Detached.Count}");
        Detached.Clear();
    }

    private static void Close()
    {
        foreach (var control in Controls) control.DisposeCache("window-closing");
        RasterTitleRuntime.Log("close", "all preview caches disposed");
        WriteSummary();
    }

    private static void Probe(string stage)
    {
        var data = new
        {
            at = DateTimeOffset.Now.ToString("O"),
            stage,
            pid = Environment.ProcessId,
            enabled = RasterTitleRuntime.Enabled,
            controls = Controls.Select(c => c.Snapshot()).ToArray(),
        };
        var json = JsonSerializer.Serialize(data, JsonOptions);
        RasterTitleRuntime.Log("probe", $"{stage}; controls={Controls.Count}");
        if (string.IsNullOrWhiteSpace(RasterTitleRuntime.DiagnosticsDirectory)) return;
        try
        {
            Directory.CreateDirectory(RasterTitleRuntime.DiagnosticsDirectory);
            File.WriteAllText(Path.Combine(RasterTitleRuntime.DiagnosticsDirectory, "raster-title-probe.json"), json);
            var safeStage = string.Concat(stage.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_'));
            File.WriteAllText(Path.Combine(RasterTitleRuntime.DiagnosticsDirectory, "raster-title-probe-" + safeStage + ".json"), json);
        }
        catch { }
    }

    private static void WriteSummary()
    {
        if (string.IsNullOrWhiteSpace(RasterTitleRuntime.DiagnosticsDirectory)) return;
        try
        {
            var data = new
            {
                at = DateTimeOffset.Now.ToString("O"),
                stage = _stage,
                pid = Environment.ProcessId,
                controls = Controls.Select(c => c.Snapshot()).ToArray(),
            };
            File.WriteAllText(Path.Combine(RasterTitleRuntime.DiagnosticsDirectory, "raster-title-summary.json"),
                JsonSerializer.Serialize(data, JsonOptions));
        }
        catch { }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}







