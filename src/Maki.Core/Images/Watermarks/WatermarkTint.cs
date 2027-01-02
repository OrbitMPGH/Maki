namespace Maki.Core.Images.Watermarks;

/// <summary>
/// Matches painted pixels to the page round them. A painter gets lines right and an even colour a few levels off,
/// which shows as a patch. The difference across the hole's rim is spread smoothly over the hole and added.
/// </summary>
public static class WatermarkTint
{
    /// <summary>The page pixels round the hole that are looked at.</summary>
    public const int Rim = 2;

    /// <summary>A larger difference across the rim, in levels, is a line and no tint.</summary>
    private const float Most = 24;

    private const int FewestPixels = 20;

    /// <summary>A share of the surroundings below this says nothing about their colour.</summary>
    private const float LeastAround = 0.1f;

    /// <summary>
    /// Corrects <paramref name="painted"/> in place where <paramref name="on"/> is set. Both pictures are RGB, three
    /// values a pixel, of the hole's box with <see cref="Rim"/> pixels round it.
    /// </summary>
    public static void Match(float[] painted, byte[] page, bool[] on, int width, int height) =>
        Match(painted.AsSpan(), page, on, width, height);

    /// <inheritdoc cref="Match(float[], byte[], bool[], int, int)"/>
    public static void Match(Span<float> painted, ReadOnlySpan<byte> page, ReadOnlySpan<bool> on, int width, int height)
    {
        var pixelCount = width * height;
        var values = new float[3 * pixelCount];
        var weights = new float[pixelCount];
        var known = 0;
        Span<float> inside = stackalloc float[3];
        Span<float> outside = stackalloc float[3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var at = y * width + x;
                if (!on[at] || !AtRim(on, x, y, width, height))
                {
                    continue;
                }

                inside.Clear();
                outside.Clear();
                var (within, around) = (0, 0);
                for (var row = Math.Max(0, y - Rim); row < Math.Min(height, y + Rim + 1); row++)
                {
                    for (var i = row * width + Math.Max(0, x - Rim); i < row * width + Math.Min(width, x + Rim + 1); i++)
                    {
                        for (var band = 0; band < 3; band++)
                        {
                            if (on[i])
                            {
                                inside[band] += painted[3 * i + band];
                            }
                            else
                            {
                                outside[band] += page[3 * i + band];
                            }
                        }

                        (within, around) = on[i] ? (within + 1, around) : (within, around + 1);
                    }
                }

                var most = around < LeastAround * (within + around) ? float.MaxValue : 0f;
                for (var band = 0; band < 3 && most < Most; band++)
                {
                    values[3 * at + band] = outside[band] / around - inside[band] / within;
                    most = Math.Max(most, Math.Abs(values[3 * at + band]));
                }

                if (most < Most)
                {
                    weights[at] = 1;
                    known++;
                }
                else
                {
                    values.AsSpan(3 * at, 3).Clear();
                }
            }
        }

        if (known < FewestPixels)
        {
            return;
        }

        var shift = Spread(values, weights, width, height);
        var channels = 3 * pixelCount;
        for (var i = 0; i < channels; i++)
        {
            painted[i] += on[i / 3] ? shift[i] : 0;
        }

        static bool AtRim(ReadOnlySpan<bool> mask, int x, int y, int width, int height)
        {
            for (var row = Math.Max(0, y - 1); row < Math.Min(height, y + 2); row++)
            {
                if (mask.Slice(row * width + Math.Max(0, x - 1), Math.Min(width, x + 2) - Math.Max(0, x - 1)).Contains(false))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Fills the pixels without a weight from those that have one, by halving the plane until all of it is known.</summary>
    private static float[] Spread(float[] values, float[] weights, int width, int height)
    {
        if (width <= 2 || height <= 2)
        {
            var (total, sum) = (0f, new float[3]);
            for (var i = 0; i < weights.Length; i++)
            {
                total += weights[i];
                for (var band = 0; band < 3; band++)
                {
                    sum[band] += values[3 * i + band];
                }
            }

            return [.. Enumerable.Range(0, values.Length).Select(i => total > 0 ? sum[i % 3] / total : 0)];
        }

        // The values are kept multiplied by their weights.
        var (halfWidth, halfHeight) = ((width + 1) / 2, (height + 1) / 2);
        var (half, halfWeights) = (new float[3 * halfWidth * halfHeight], new float[halfWidth * halfHeight]);
        for (var i = 0; i < weights.Length; i++)
        {
            var to = i / width / 2 * halfWidth + i % width / 2;
            halfWeights[to] += weights[i];
            for (var band = 0; band < 3; band++)
            {
                half[3 * to + band] += values[3 * i + band];
            }
        }

        for (var i = 0; i < half.Length; i++)
        {
            half[i] /= Math.Max(1, halfWeights[i / 3]);
        }

        for (var i = 0; i < halfWeights.Length; i++)
        {
            halfWeights[i] = Math.Min(1, halfWeights[i]);
        }

        var coarse = Spread(half, halfWeights, halfWidth, halfHeight);
        var spread = new float[values.Length];
        for (var y = 0; y < height; y++)
        {
            var (y0, y1, down) = Between(y, halfHeight);
            for (var x = 0; x < width; x++)
            {
                var at = y * width + x;
                var (x0, x1, right) = Between(x, halfWidth);
                for (var band = 0; band < 3; band++)
                {
                    var above = coarse[3 * (y0 * halfWidth + x0) + band] * (1 - right) + coarse[3 * (y0 * halfWidth + x1) + band] * right;
                    var below = coarse[3 * (y1 * halfWidth + x0) + band] * (1 - right) + coarse[3 * (y1 * halfWidth + x1) + band] * right;
                    spread[3 * at + band] = values[3 * at + band] + (1 - weights[at]) * (above * (1 - down) + below * down);
                }
            }
        }

        return spread;

        static (int From, int To, float Share) Between(int at, int length)
        {
            var place = Math.Max(0, (at + 0.5f) / 2 - 0.5f);
            var from = Math.Min(length - 1, (int)place);
            return (from, Math.Min(length - 1, from + 1), place - from);
        }
    }
}
