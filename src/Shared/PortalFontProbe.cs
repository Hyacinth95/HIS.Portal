using System.Globalization;
using System.Text.Json.Serialization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace HIS.Portal.Shared;

/// <summary>
/// Real-text diagnostics shared by the Host/App self-tests and the UI font regression.
/// It reports the resolved control properties and the <see cref="GlyphTypeface"/> that Avalonia's
/// shaper actually selected for each shaped run, so a declared family list is never mistaken for
/// the rendered Chinese face.
/// </summary>
internal sealed record PortalFontRunInfo(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("family")] string FamilyName,
    [property: JsonPropertyName("typographicFamily")] string? TypographicFamilyName,
    [property: JsonPropertyName("weight")] string Weight,
    [property: JsonPropertyName("style")] string Style,
    [property: JsonPropertyName("emSize")] double EmSize);

internal sealed record PortalFontControlInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("controlType")] string ControlType,
    [property: JsonPropertyName("fontFamily")] string FontFamily,
    [property: JsonPropertyName("fontSize")] double FontSize,
    [property: JsonPropertyName("fontWeight")] string FontWeight,
    [property: JsonPropertyName("fontStyle")] string FontStyle,
    [property: JsonPropertyName("lineHeight")] double? LineHeight,
    [property: JsonPropertyName("visibleRuns")] IReadOnlyList<PortalFontRunInfo> VisibleRuns,
    [property: JsonPropertyName("standardRuns")] IReadOnlyList<PortalFontRunInfo> StandardRuns);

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
    [property: JsonPropertyName("familyName")] string FamilyName,
    [property: JsonPropertyName("typographicFamilyName")] string? TypographicFamilyName,
    [property: JsonPropertyName("faceName")] string? FaceName,
    [property: JsonPropertyName("platformTypeface")] string PlatformTypeface,
    [property: JsonPropertyName("sampleWidth")] double SampleWidth,
    [property: JsonPropertyName("layoutFamily")] string? LayoutFamily,
    [property: JsonPropertyName("layoutWidth")] double LayoutWidth);

internal sealed record PortalFontCompositeProbe(
    [property: JsonPropertyName("familyList")] string FamilyList,
    [property: JsonPropertyName("weight")] string Weight,
    [property: JsonPropertyName("glyphFamily")] string? GlyphFamily,
    [property: JsonPropertyName("latinLayoutFamily")] string? LatinLayoutFamily,
    [property: JsonPropertyName("chineseLayoutFamily")] string? ChineseLayoutFamily,
    [property: JsonPropertyName("sampleWidth")] double SampleWidth);

internal sealed record PortalFontProbeReport(
    [property: JsonPropertyName("sample")] string Sample,
    [property: JsonPropertyName("renderScaling")] double RenderScaling,
    [property: JsonPropertyName("clientWidth")] double ClientWidth,
    [property: JsonPropertyName("clientHeight")] double ClientHeight,
    [property: JsonPropertyName("controls")] IReadOnlyList<PortalFontControlInfo> Controls,
    [property: JsonPropertyName("characterMatches")] IReadOnlyList<PortalFontCharacterMatch> CharacterMatches,
    [property: JsonPropertyName("familyAvailability")] IReadOnlyList<PortalFontFamilyAvailability> FamilyAvailability,
    [property: JsonPropertyName("faceProbes")] IReadOnlyList<PortalFontFaceInfo> FaceProbes,
    [property: JsonPropertyName("compositeProbes")] IReadOnlyList<PortalFontCompositeProbe> CompositeProbes);

internal static class PortalFontProbe
{
    internal const string StandardSample = "门户页面导航工作台欢迎 AaBb 0123456789";

    private const string CharacterSample = "门户页面导航工作台欢迎Aa0";

    internal static PortalFontProbeReport Inspect(Window window, params (string Name, Control Control)[] controls)
    {
        var topLevel = TopLevel.GetTopLevel(window);
        var results = new List<PortalFontControlInfo>(controls.Length);
        foreach (var (name, control) in controls)
            results.Add(InspectControl(control, name));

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
                "Segoe UI Variable Display",
                "Segoe UI Variable",
                "Segoe UI",
                "Microsoft YaHei UI",
                "Cascadia Mono",
                "Consolas",
                "Segoe Fluent Icons"),
            ProbeFaces(
                "Segoe UI Variable Text",
                "Segoe UI Variable Display",
                "Segoe UI",
                "Microsoft YaHei UI",
                "Cascadia Mono",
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
                "Segoe UI, Microsoft YaHei UI"));
    }

    internal static IReadOnlyList<PortalFontCompositeProbe> ProbeComposites(params string[] familyLists)
    {
        var result = new List<PortalFontCompositeProbe>(familyLists.Length);
        foreach (var familyList in familyLists)
        {
            var fontFamily = new FontFamily(familyList);
            foreach (var weight in new[] { FontWeight.Normal, FontWeight.DemiBold })
            {
                var typeface = new Typeface(fontFamily, FontStyle.Normal, weight);
                var glyphFamily = FontManager.Current.TryGetGlyphTypeface(typeface, out var glyph)
                    ? glyph.FamilyName
                    : null;
                var layout = new TextLayout("Aa 0123456789 门户", typeface, 13, Brushes.Black);
                var runs = ReadRuns(layout);
                result.Add(new PortalFontCompositeProbe(
                    familyList,
                    weight.ToString(),
                    glyphFamily,
                    runs.FirstOrDefault(run => run.Text.Any(char.IsAsciiLetter))?.FamilyName,
                    runs.FirstOrDefault(run => run.Text.Any(character => character is >= '\u4E00' and <= '\u9FFF'))?.FamilyName,
                    layout.Width));
            }
        }

        return result;
    }

    internal static IReadOnlyList<PortalFontFaceInfo> ProbeFaces(params string[] families)
    {
        var result = new List<PortalFontFaceInfo>(families.Length);
        foreach (var family in families)
        {
            if (!FontManager.Current.SystemFonts.TryGetGlyphTypeface(
                    family,
                    FontStyle.Normal,
                    FontWeight.Normal,
                    FontStretch.Normal,
                    out var glyph))
            {
                result.Add(new PortalFontFaceInfo(family, string.Empty, null, null, "missing", 0, null, 0));
                continue;
            }

            var layout = new TextLayout(
                "AvaClient 门户 0123456789",
                new Typeface(glyph.FamilyName, FontStyle.Normal, FontWeight.Normal),
                13,
                Brushes.Black);
            var requestedLayout = new TextLayout(
                "AvaClient 门户 0123456789",
                new Typeface(new FontFamily(family), FontStyle.Normal, FontWeight.Normal),
                13,
                Brushes.Black);
            var requestedRuns = ReadRuns(requestedLayout);
            var layoutFamily = requestedRuns
                .FirstOrDefault(run => run.Text.Any(char.IsAsciiLetter))?
                .FamilyName;
            result.Add(new PortalFontFaceInfo(
                family,
                glyph.FamilyName,
                glyph.TypographicFamilyName,
                glyph.FaceNames.Values.FirstOrDefault(),
                glyph.PlatformTypeface?.GetType().Name ?? string.Empty,
                layout.Width,
                layoutFamily,
                requestedLayout.Width));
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

        var lineHeight = control is TextBlock { LineHeight: var height } && !double.IsNaN(height)
            ? height
            : (double?)null;

        var visibleRuns = new List<PortalFontRunInfo>();
        if (control is TextBlock { TextLayout: { } actualLayout })
            visibleRuns.AddRange(ReadRuns(actualLayout));

        var standardRuns = ReadRuns(new TextLayout(StandardSample, typeface, size, Brushes.Black));

        return new PortalFontControlInfo(
            name,
            control.GetType().Name,
            family.ToString(),
            size,
            weight.ToString(),
            style.ToString(),
            lineHeight,
            visibleRuns,
            standardRuns);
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

                var glyphs = glyphRun.GlyphTypeface;
                runs.Add(new PortalFontRunInfo(
                    glyphRun.Characters.ToString(),
                    glyphs.FamilyName,
                    glyphs.TypographicFamilyName,
                    glyphs.Weight.ToString(),
                    glyphs.Style.ToString(),
                    glyphRun.FontRenderingEmSize));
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

