using System;
using System.Diagnostics.CodeAnalysis;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Avalonia.Media;
using Avalonia.Media.Fonts;
using SkiaSharp;

namespace Avalonia.Skia
{
    public class SkiaTypeface : IPlatformTypeface, IVariationDesignPositionReadback
    {
        private static int s_nativeDisposeCount;

        private readonly NormalizedVariationPosition _variationPosition;
        private int _disposed;

        public SkiaTypeface(SKTypeface typeface, FontSimulations fontSimulations)
            : this(typeface, fontSimulations, default)
        {
        }

        private SkiaTypeface(SKTypeface typeface, FontSimulations fontSimulations, NormalizedVariationPosition variation)
        {
            SKTypeface = typeface ?? throw new ArgumentNullException(nameof(typeface));
            FontSimulations = fontSimulations;
            Weight = (FontWeight)typeface.FontWeight;
            Style = typeface.FontStyle.Slant.ToAvalonia();
            Stretch = (FontStretch)typeface.FontWidth;
            _variationPosition = variation;
        }

        public SKTypeface SKTypeface { get; }

        internal NormalizedVariationPosition VariationPosition => _variationPosition;

        public FontSimulations FontSimulations { get; }

        public string FamilyName => SKTypeface.FamilyName;

        public FontWeight Weight { get; }

        public FontStyle Style { get; }

        public FontStretch Stretch { get; }

        IPlatformTypeface IPlatformTypeface.WithVariation(NormalizedVariationPosition variation)
        {
            // A matching request record does not prove the native face is at
            // that position; always compare real native coordinates.
            var parameters = SKTypeface.VariationDesignParameters;
            if (parameters is null || parameters.Length == 0)
            {
                // Static face: there is no axis to satisfy. Non-default requests
                // are deliberately ignored, matching the existing static contract.
                return this;
            }

            var current = SKTypeface.VariationDesignPosition;
            var targets = new List<SKFontVariationPositionCoordinate>(parameters.Length);
            var differs = false;

            foreach (var parameter in parameters)
            {
                var target = parameter.Default;
                if (variation.TryGetDesignCoordinate((OpenTypeTag)(uint)parameter.Tag, out var design))
                {
                    target = design;
                }

                var currentValue = parameter.Default;
                if (current is not null)
                {
                    foreach (var position in current)
                    {
                        if ((uint)position.Axis == (uint)parameter.Tag)
                        {
                            currentValue = position.Value;
                            break;
                        }
                    }
                }


                if (Math.Abs(currentValue - target) > 0.01f)
                {
                    differs = true;
                }

                targets.Add(new SKFontVariationPositionCoordinate
                {
                    Axis = (uint)parameter.Tag,
                    Value = target
                });
            }

            if (!differs)
            {
                return this;
            }

            SKTypeface clone;
            try
            {
                clone = SKTypeface.Clone(targets.ToArray());
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"Skia variation clone failed for target default/design position: {ex.Message}", ex);
            }

            if (clone is null || ReferenceEquals(clone, SKTypeface))
            {
                throw new InvalidOperationException(
                    "Skia variation clone did not produce a distinct native typeface for a non-matching target.");
            }

            var simulations = FontSimulations;
            if ((simulations & FontSimulations.Bold) != 0 &&
                variation.TryGetDesignCoordinate(OpenTypeTag.Parse("wght"), out var weight) &&
                weight >= 600f)
            {
                simulations &= ~FontSimulations.Bold;
            }

            return new SkiaTypeface(clone, simulations, variation);
        }

        public SKFont CreateSKFont(float size)
        {
            return new(SKTypeface, size, skewX: (FontSimulations & FontSimulations.Oblique) != 0 ? -0.3f : 0.0f)
            {
                LinearMetrics = true,
                Embolden = (FontSimulations & FontSimulations.Bold) != 0
            };
        }

        public bool TryGetTable(OpenTypeTag tag, out ReadOnlyMemory<byte> table)
        {
            table = default;

            if (SKTypeface.TryGetTableData(tag, out var data))
            {
                table = data;

                return true;
            }

            return false;
        }

        public bool TryGetStream([NotNullWhen(true)] out Stream? stream)
        {
            try
            {
                var asset = SKTypeface.OpenStream();
                var size = asset.Length;
                var buffer = new byte[size];

                asset.Read(buffer, size);

                stream = new MemoryStream(buffer);

                return true;
            }
            catch
            {
                stream = null;

                return false;
            }
        }

        bool IVariationDesignPositionReadback.TryReadVariationDesignPositions(
            out VariationDesignPosition[]? positions)
        {
            // Read the native face's actual design-space position. This is deliberately
            // SKTypeface-derived rather than the normalized position we asked for, so a
            // clone that silently dropped or clamped an axis is detected.
            var native = SKTypeface.VariationDesignPosition;
            if (native is null || native.Length == 0)
            {
                positions = null;
                return false;
            }

            var result = new VariationDesignPosition[native.Length];
            for (var i = 0; i < native.Length; i++)
            {
                result[i] = new VariationDesignPosition((uint)native[i].Axis, native[i].Value);
            }

            positions = result;
            return true;
        }

        // Dispose is idempotent so the native SKTypeface is released exactly once even if
        // an ownership bug calls it twice. s_nativeDisposeCount counts real native
        // releases and is read by the A-specific harness via reflection.
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            SKTypeface.Dispose();
            Interlocked.Increment(ref s_nativeDisposeCount);
        }
    }
}

