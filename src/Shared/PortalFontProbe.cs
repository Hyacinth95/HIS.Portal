using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using Avalonia.VisualTree;

namespace HIS.Portal.Shared;

/// <summary>
/// Real-text diagnostics shared by the Host/App self-tests and the UI font regression.
/// It reports the resolved control properties and the <see cref="GlyphTypeface"/> that Avalonia's
/// shaper actually selected for each shaped run, including the actual weight and font simulations,
/// so a declared quote or a family name is never mistaken for the rendered face.
/// </summary>
internal sealed record PortalFontRunInfo(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("family")] string FamilyName,
    [property: JsonPropertyName("typographicFamily")] string? TypographicFamilyName,
    [property: JsonPropertyName("faceName")] string? FaceName,
    [property: JsonPropertyName("weight")] string Weight,
    [property: JsonPropertyName("style")] string Style,
    [property: JsonPropertyName("emSize")] double EmSize,
    [property: JsonPropertyName("simulations")] string Simulations,
    [property: JsonPropertyName("simulatedBold")] bool SimulatedBold,
    [property: JsonPropertyName("variationAxes")] IReadOnlyList<string> VariationAxes);

internal sealed record PortalFontControlInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("controlType")] string ControlType,
    [property: JsonPropertyName("fontFamily")] string FontFamily,
    [property: JsonPropertyName("fontSize")] double FontSize,
    [property: JsonPropertyName("fontWeight")] string FontWeight,
    [property: JsonPropertyName("fontStyle")] string FontStyle,
    [property: JsonPropertyName("lineHeight")] double? LineHeight,
    [property: JsonPropertyName("letterSpacing")] double LetterSpacing,
    [property: JsonPropertyName("textRenderingMode")] string TextRenderingMode,
    [property: JsonPropertyName("textHintingMode")] string TextHintingMode,
    [property: JsonPropertyName("baselinePixelAlignment")] string BaselinePixelAlignment,
    [property: JsonPropertyName("layoutWidth")] double? LayoutWidth,
    [property: JsonPropertyName("layoutHeight")] double? LayoutHeight,
    [property: JsonPropertyName("layoutBaseline")] double? LayoutBaseline,
    [property: JsonPropertyName("left")] double? Left,
    [property: JsonPropertyName("top")] double? Top,
    [property: JsonPropertyName("buttonAncestor")] string? ButtonAncestor,
    [property: JsonPropertyName("visibleRuns")] IReadOnlyList<PortalFontRunInfo> VisibleRuns,
    [property: JsonPropertyName("standardRuns")] IReadOnlyList<PortalFontRunInfo> StandardRuns,
    [property: JsonPropertyName("requestedFontVariations")] string? RequestedFontVariations,
    [property: JsonPropertyName("normalizedVariationReadback")] string NormalizedVariationReadback);

internal sealed record PortalFontCharacterMatch(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("family")] string FamilyName,
    [property: JsonPropertyName("typographicFamily")] string? TypographicFamilyName);

internal sealed record PortalFontFamilyAvailability(
    [property: JsonPropertyName("family")] string Family,
    [property: JsonPropertyName("available")] bool Available,
    [property: JsonPropertyName("typefaceCount")] int TypefaceCount);

internal sealed record PortalFontFaceInfo(
    [property: JsonPropertyName("requestedFamily")] string RequestedFamily,
    [property: JsonPropertyName("requestedWeight")] string RequestedWeight,
    [property: JsonPropertyName("familyName")] string FamilyName,
    [property: JsonPropertyName("typographicFamilyName")] string? TypographicFamilyName,
    [property: JsonPropertyName("faceName")] string? FaceName,
    [property: JsonPropertyName("actualWeight")] string ActualWeight,
    [property: JsonPropertyName("simulations")] string Simulations,
    [property: JsonPropertyName("platformTypeface")] string PlatformTypeface,
    [property: JsonPropertyName("sampleWidth")] double SampleWidth,
    [property: JsonPropertyName("layoutFamily")] string? LayoutFamily,
    [property: JsonPropertyName("layoutWeight")] string? LayoutWeight,
    [property: JsonPropertyName("layoutSimulations")] string? LayoutSimulations,
    [property: JsonPropertyName("layoutWidth")] double LayoutWidth);

internal sealed record PortalFontCompositeProbe(
    [property: JsonPropertyName("familyList")] string FamilyList,
    [property: JsonPropertyName("requestedWeight")] string RequestedWeight,
    [property: JsonPropertyName("glyphFamily")] string? GlyphFamily,
    [property: JsonPropertyName("glyphTypographicFamily")] string? GlyphTypographicFamily,
    [property: JsonPropertyName("glyphFaceName")] string? GlyphFaceName,
    [property: JsonPropertyName("glyphWeight")] string? GlyphWeight,
    [property: JsonPropertyName("simulations")] string? Simulations,
    [property: JsonPropertyName("latinLayoutFamily")] string? LatinLayoutFamily,
    [property: JsonPropertyName("latinLayoutTypographicFamily")] string? LatinLayoutTypographicFamily,
    [property: JsonPropertyName("latinLayoutFaceName")] string? LatinLayoutFaceName,
    [property: JsonPropertyName("latinLayoutWeight")] string? LatinLayoutWeight,
    [property: JsonPropertyName("latinLayoutSimulations")] string? LatinLayoutSimulations,
    [property: JsonPropertyName("chineseLayoutFamily")] string? ChineseLayoutFamily,
    [property: JsonPropertyName("sampleWidth")] double SampleWidth);

internal sealed record PortalFontMonoStackProbe(
    [property: JsonPropertyName("familyList")] string FamilyList,
    [property: JsonPropertyName("requestedWeight")] string RequestedWeight,
    [property: JsonPropertyName("glyphFamily")] string? GlyphFamily,
    [property: JsonPropertyName("glyphTypographicFamily")] string? GlyphTypographicFamily,
    [property: JsonPropertyName("glyphFaceName")] string? GlyphFaceName,
    [property: JsonPropertyName("glyphWeight")] string? GlyphWeight,
    [property: JsonPropertyName("simulations")] string? Simulations,
    [property: JsonPropertyName("digitText")] string? DigitText,
    [property: JsonPropertyName("digitFamily")] string? DigitFamily,
    [property: JsonPropertyName("digitTypographicFamily")] string? DigitTypographicFamily,
    [property: JsonPropertyName("digitFaceName")] string? DigitFaceName,
    [property: JsonPropertyName("digitWeight")] string? DigitWeight,
    [property: JsonPropertyName("digitSimulations")] string? DigitSimulations,
    [property: JsonPropertyName("width")] double Width);

internal sealed record PortalFontProbeReport(
    [property: JsonPropertyName("sample")] string Sample,
    [property: JsonPropertyName("renderScaling")] double RenderScaling,
    [property: JsonPropertyName("clientWidth")] double ClientWidth,
    [property: JsonPropertyName("clientHeight")] double ClientHeight,
    [property: JsonPropertyName("controls")] IReadOnlyList<PortalFontControlInfo> Controls,
    [property: JsonPropertyName("characterMatches")] IReadOnlyList<PortalFontCharacterMatch> CharacterMatches,
    [property: JsonPropertyName("familyAvailability")] IReadOnlyList<PortalFontFamilyAvailability> FamilyAvailability,
    [property: JsonPropertyName("faceProbes")] IReadOnlyList<PortalFontFaceInfo> FaceProbes,
    [property: JsonPropertyName("compositeProbes")] IReadOnlyList<PortalFontCompositeProbe> CompositeProbes,
    [property: JsonPropertyName("monoStackProbes")] IReadOnlyList<PortalFontMonoStackProbe> MonoStackProbes);

internal static class PortalFontProbe
{
    internal const string StandardSample = "门户页面导航工作台欢迎 AaBb 0123456789";

    private const string CharacterSample = "门户页面导航工作台欢迎Aa0";

    internal static PortalFontProbeReport Inspect(Window window, params (string Name, Control Control)[] controls)
    {
        var topLevel = TopLevel.GetTopLevel(window);
        var results = new List<PortalFontControlInfo>(controls.Length);
        foreach (var (name, control) in controls)
        {
            var info = control is TextBox textBox ? InspectTextBox(textBox, name) : InspectControl(control, name);
            var origin = control.TranslatePoint(new Point(0, 0), window);
            results.Add(info with { Left = origin?.X, Top = origin?.Y });
        }

        var characterMatches = new List<PortalFontCharacterMatch>();
        if (controls.Length > 0)
        {
            var reference = controls[0].Control;
            var family = TextElement.GetFontFamily(reference) ?? FontFamily.Default;
            var style = TextElement.GetFontStyle(reference);
            var weight = TextElement.GetFontWeight(reference);
            var stretch = TextElement.GetFontStretch(reference);
            foreach (var character in CharacterSample)
            {
                var match = MatchCharacter(character, family, style, weight, stretch);
                if (match is not null)
                    characterMatches.Add(match);
            }
        }

        return new PortalFontProbeReport(
            StandardSample,
            topLevel?.RenderScaling ?? 1,
            window.ClientSize.Width,
            window.ClientSize.Height,
            results,
            characterMatches,
            CheckFamilies(
                "Segoe UI Variable Text",
                "Segoe UI Variable Text Regular",
                "Segoe UI Variable Text Semibold",
                "Segoe UI Variable Display",
                "Segoe UI Variable Display Regular",
                "Segoe UI Variable Display Semibold",
                "Segoe UI Variable",
                "Segoe UI Semibold",
                "Segoe UI",
                "Microsoft YaHei UI",
                "Cascadia Mono",
                "Consolas",
                "Segoe Fluent Icons"),
            ProbeFaces(
                "Segoe UI Variable Text",
                "Segoe UI Variable Text Regular",
                "Segoe UI Variable Text Semibold",
                "Segoe UI Variable Display",
                "Segoe UI Variable Display Regular",
                "Segoe UI Variable Display Semibold",
                "Segoe UI Variable",
                "Segoe UI Semibold",
                "Segoe UI",
                "Microsoft YaHei UI",
                "Cascadia Mono",
                "Consolas",
                "Segoe Fluent Icons"),
            ProbeComposites(
                "Segoe UI Variable Text",
                "Segoe UI Variable",
                "Segoe UI Variable, Microsoft YaHei UI",
                "Segoe UI Variable, Segoe UI, Microsoft YaHei UI",
                "Segoe UI Variable Text, Microsoft YaHei UI",
                "Segoe UI Variable Text, Segoe UI",
                "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI",
                "Segoe UI Variable Display",
                "Segoe UI Variable Display, Microsoft YaHei UI",
                "Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI",
                "Segoe UI Variable Text, Segoe UI Variable, Segoe UI, Microsoft YaHei UI",
                "Segoe UI Variable Display, Segoe UI Variable, Segoe UI, Microsoft YaHei UI",
                "Segoe UI, Microsoft YaHei UI"),
            ProbeMonoStack("Cascadia Mono, Consolas, monospace"));
    }

    internal static IReadOnlyList<PortalFontMonoStackProbe> ProbeMonoStack(string familyList)
    {
        var result = new List<PortalFontMonoStackProbe>(3);
        foreach (var weight in new[] { FontWeight.Normal, FontWeight.DemiBold, FontWeight.Bold })
        {
            var typeface = new Typeface(new FontFamily(familyList), FontStyle.Normal, weight);
            GlyphTypeface? glyph = null;
            FontManager.Current.TryGetGlyphTypeface(typeface, out glyph);
            var layout = new TextLayout("0123456789", typeface, 12, Brushes.Black);
            var digit = ReadRuns(layout).FirstOrDefault(run => run.Text.Any(char.IsDigit));
            result.Add(new PortalFontMonoStackProbe(
                familyList,
                weight.ToString(),
                glyph?.FamilyName,
                glyph?.TypographicFamilyName,
                glyph?.FaceNames.Values.FirstOrDefault(),
                glyph?.Weight.ToString(),
                glyph?.FontSimulations.ToString(),
                digit?.Text,
                digit?.FamilyName,
                digit?.TypographicFamilyName,
                digit?.FaceName,
                digit?.Weight,
                digit?.Simulations,
                layout.Width));
        }

        return result;
    }

    internal static string HashAsset(Uri uri)
    {
        using var stream = AssetLoader.Open(uri);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    internal static IReadOnlyList<PortalFontCompositeProbe> ProbeComposites(params string[] familyLists)
    {
        var result = new List<PortalFontCompositeProbe>(familyLists.Length * 2);
        foreach (var familyList in familyLists)
        {
            var fontFamily = new FontFamily(familyList);
            foreach (var weight in new[] { FontWeight.Normal, FontWeight.DemiBold })
            {
                var typeface = new Typeface(fontFamily, FontStyle.Normal, weight);
                GlyphTypeface? glyph = null;
                FontManager.Current.TryGetGlyphTypeface(typeface, out glyph);
                var layout = new TextLayout("Aa 0123456789 门户", typeface, 13, Brushes.Black);
                var runs = ReadRuns(layout);
                var latin = runs.FirstOrDefault(run => run.Text.Any(char.IsAsciiLetter));
                var chinese = runs.FirstOrDefault(
                    run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF'));
                result.Add(new PortalFontCompositeProbe(
                    familyList,
                    weight.ToString(),
                    glyph?.FamilyName,
                    glyph?.TypographicFamilyName,
                    glyph?.FaceNames.Values.FirstOrDefault(),
                    glyph?.Weight.ToString(),
                    glyph?.FontSimulations.ToString(),
                    latin?.FamilyName,
                    latin?.TypographicFamilyName,
                    latin?.FaceName,
                    latin?.Weight,
                    latin?.Simulations,
                    chinese?.FamilyName,
                    layout.Width));
            }
        }

        return result;
    }

    internal static IReadOnlyList<PortalFontFaceInfo> ProbeFaces(params string[] families)
    {
        var result = new List<PortalFontFaceInfo>(families.Length * 3);
        foreach (var family in families)
        {
            foreach (var requestedWeight in new[] { FontWeight.Normal, FontWeight.DemiBold, FontWeight.Bold })
            {
                if (!FontManager.Current.SystemFonts.TryGetGlyphTypeface(
                        family,
                        FontStyle.Normal,
                        requestedWeight,
                        FontStretch.Normal,
                        out var glyph))
                {
                    result.Add(new PortalFontFaceInfo(
                        family, requestedWeight.ToString(), string.Empty, null, null, "missing", "missing",
                        "missing", 0, null, null, null, 0));
                    continue;
                }

                var requestedLayout = new TextLayout(
                    "AvaClient 门户 0123456789",
                    new Typeface(new FontFamily(family), FontStyle.Normal, requestedWeight),
                    13,
                    Brushes.Black);
                var requestedRuns = ReadRuns(requestedLayout);
                var latin = requestedRuns.FirstOrDefault(run => run.Text.Any(char.IsAsciiLetter));
                result.Add(new PortalFontFaceInfo(
                    family,
                    requestedWeight.ToString(),
                    glyph.FamilyName,
                    glyph.TypographicFamilyName,
                    glyph.FaceNames.Values.FirstOrDefault(),
                    glyph.Weight.ToString(),
                    glyph.FontSimulations.ToString(),
                    glyph.PlatformTypeface?.GetType().Name ?? string.Empty,
                    requestedLayout.Width,
                    latin?.FamilyName,
                    latin?.Weight,
                    latin?.Simulations,
                    requestedLayout.Width));
            }
        }

        return result;
    }

    internal static IReadOnlyList<PortalFontFamilyAvailability> CheckFamilies(params string[] families)
    {
        var result = new List<PortalFontFamilyAvailability>(families.Length);
        foreach (var family in families)
        {
            var available = FontManager.Current.SystemFonts.TryGetFamilyTypefaces(family, out var typefaces);
            result.Add(new PortalFontFamilyAvailability(
                family,
                available,
                available ? typefaces?.Count ?? 0 : 0));
        }

        return result;
    }

    internal static PortalFontControlInfo InspectControl(Control control, string name)
    {
        var family = TextElement.GetFontFamily(control) ?? FontFamily.Default;
        var size = TextElement.GetFontSize(control);
        var weight = TextElement.GetFontWeight(control);
        var style = TextElement.GetFontStyle(control);
        var stretch = TextElement.GetFontStretch(control);
        var typeface = new Typeface(family, style, weight, stretch);

        var lineHeight = control switch
        {
            TextBlock { LineHeight: var textHeight } when !double.IsNaN(textHeight) => textHeight,
            TextBox { LineHeight: var boxHeight } when !double.IsNaN(boxHeight) => boxHeight,
            _ => (double?)null
        };

        var visibleRuns = new List<PortalFontRunInfo>();
        TextLayout? actualLayout = null;
        if (control is TextBlock { TextLayout: { } blockLayout })
        {
            actualLayout = blockLayout;
            visibleRuns.AddRange(ReadRuns(actualLayout));
        }

        var standardRuns = ReadRuns(new TextLayout(StandardSample, typeface, size, Brushes.Black));
        var button = control.GetVisualAncestors().OfType<Button>().FirstOrDefault();
        var letterSpacing = control is TextBlock textBlock ? textBlock.LetterSpacing : 0;
        var (layoutWidth, layoutHeight, layoutBaseline) = LayoutMetrics(actualLayout);

        return new PortalFontControlInfo(
            name,
            control.GetType().Name,
            family.ToString(),
            size,
            weight.ToString(),
            style.ToString(),
            lineHeight,
            letterSpacing,
            TextOptions.GetTextRenderingMode(control).ToString(),
            TextOptions.GetTextHintingMode(control).ToString(),
            TextOptions.GetBaselinePixelAlignment(control).ToString(),
            layoutWidth,
            layoutHeight,
            layoutBaseline,
            null,
            null,
            button is null ? null : $"{button.GetType().Name}:{button.Name}:{button.Classes}",
            visibleRuns,
            standardRuns,
            ReadRequestedVariations(control),
            "normalized positions are not exposed by the public Avalonia 12.2 API; axes/range are recorded");
    }

    private static (double? Width, double? Height, double? Baseline) LayoutMetrics(TextLayout? layout)
    {
        if (layout is null)
            return (null, null, null);

        var baseline = layout.TextLines.Count > 0 ? layout.TextLines[0].Baseline : (double?)null;
        return (layout.Width, layout.Height, baseline);
    }

    /// <summary>Reads a Button's real content text layout, including string content presenters.</summary>
    internal static PortalFontControlInfo InspectButton(Button button, string name)
    {
        var textBlock = button.GetVisualDescendants().OfType<TextBlock>()
            .FirstOrDefault(block => block.TextLayout is not null);
        if (textBlock is not null)
            return InspectControl(textBlock, name);

        var presenter = button.GetVisualDescendants().OfType<TextPresenter>()
            .FirstOrDefault(item => item.TextLayout is not null);
        if (presenter?.TextLayout is not { } layout)
            return InspectControl(button, name);

        var info = InspectControl(button, name);
        var (layoutWidth, layoutHeight, layoutBaseline) = LayoutMetrics(layout);
        return info with
        {
            VisibleRuns = ReadRuns(layout),
            LayoutWidth = layoutWidth,
            LayoutHeight = layoutHeight,
            LayoutBaseline = layoutBaseline
        };
    }

    /// <summary>Reads the TextBox's actual inner TextPresenter layout after the caller has set text.</summary>
    internal static PortalFontControlInfo InspectTextBox(TextBox textBox, string name)
    {
        var info = InspectControl(textBox, name);
        var presenter = textBox.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (presenter?.TextLayout is not { } layout)
            return info;

        var (layoutWidth, layoutHeight, layoutBaseline) = LayoutMetrics(layout);
        return info with
        {
            VisibleRuns = ReadRuns(layout),
            LetterSpacing = presenter.LetterSpacing,
            LayoutWidth = layoutWidth,
            LayoutHeight = layoutHeight,
            LayoutBaseline = layoutBaseline
        };
    }

    private static IReadOnlyList<string> ReadVariationAxes(GlyphTypeface glyph)
    {
        var property = glyph.GetType().GetProperty("VariationAxes");
        if (property?.GetValue(glyph) is not System.Collections.IEnumerable axes)
            return Array.Empty<string>();
        var result = new List<string>();
        foreach (var axis in axes)
        {
            if (axis is null) continue;
            var type = axis.GetType();
            var tag = type.GetProperty("Tag")?.GetValue(axis)?.ToString();
            var min = type.GetProperty("MinimumValue")?.GetValue(axis);
            var max = type.GetProperty("MaximumValue")?.GetValue(axis);
            var def = type.GetProperty("DefaultValue")?.GetValue(axis);
            result.Add($"{tag}:{min}-{max} default={def}");
        }
        return result;
    }

    private static string? ReadRequestedVariations(Control control)
    {
        var property = control.GetType().GetProperty("FontVariations");
        return property?.GetValue(control)?.ToString();
    }

    internal static IReadOnlyList<PortalFontRunInfo> ReadRuns(TextLayout layout)
    {
        var runs = new List<PortalFontRunInfo>();
        foreach (var line in layout.TextLines)
        {
            foreach (var run in line.TextRuns)
            {
                if (run is not ShapedTextRun { GlyphRun: { } glyphRun })
                    continue;

                var glyph = glyphRun.GlyphTypeface;
                runs.Add(new PortalFontRunInfo(
                    glyphRun.Characters.ToString(),
                    glyph.FamilyName,
                    glyph.TypographicFamilyName,
                    glyph.FaceNames.Values.FirstOrDefault(),
                    glyph.Weight.ToString(),
                    glyph.Style.ToString(),
                    glyphRun.FontRenderingEmSize,
                    glyph.FontSimulations.ToString(),
                    (glyph.FontSimulations & FontSimulations.Bold) != 0,
                    ReadVariationAxes(glyph)));
            }
        }

        return runs;
    }

    internal static PortalFontCharacterMatch? MatchCharacter(
        char character,
        FontFamily family,
        FontStyle style,
        FontWeight weight,
        FontStretch stretch)
    {
        if (!FontManager.Current.TryMatchCharacter(
                char.ConvertToUtf32(character.ToString(), 0),
                style,
                weight,
                stretch,
                family,
                CultureInfo.GetCultureInfo("zh-CN"),
                out var match))
            return null;

        return FontManager.Current.TryGetGlyphTypeface(match, out var typeface)
            ? new PortalFontCharacterMatch(character.ToString(), typeface.FamilyName, typeface.TypographicFamilyName)
            : null;
    }
}


