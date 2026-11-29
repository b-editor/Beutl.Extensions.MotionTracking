namespace Beutl.Extensions.MotionTracking.Tracking;

/// <summary>A spot to place a tracker on, with its pixel centre at integer coordinates like the trackers use.</summary>
internal readonly record struct FeatureCandidate(int X, int Y, float Strength);

/// <summary>Looks for the spots of a frame that a tracker can hold on to: corners and texture rather than flat areas and straight edges.</summary>
internal static class FeatureFinder
{
    /// <summary>Below this a tracker slides along an edge or loses a flat area at once. Measured on real footage.</summary>
    public const float Weak = 1.5f;

    /// <summary>From this on a spot tracks reliably.</summary>
    public const float Good = 8f;

    /// <summary>Puts a strength from <see cref="PatchTracker.MeasureFeature"/> into words for an agent.</summary>
    public static string Rate(float strength) => strength switch
    {
        < Weak => "weak",
        < Good => "fair",
        _ => "good",
    };

    /// <summary>
    /// The most distinct spots whose pattern fits in the frame, with their centres inside a region, strongest first and
    /// at least <paramref name="minDistance"/> apart. The strength is that of <see cref="PatchTracker.MeasureFeature"/>.
    /// </summary>
    /// <param name="left">The region, as pixel centres from <paramref name="left"/> to <paramref name="right"/> inclusive.</param>
    public static List<FeatureCandidate> Find(
        GrayImage image,
        int left,
        int top,
        int right,
        int bottom,
        int halfWidth,
        int halfHeight,
        int count,
        double minDistance)
    {
        int width = image.Width;
        int height = image.Height;

        // The pattern and the differences taken at its edge stay inside the frame.
        left = Math.Max(left, halfWidth + 1);
        top = Math.Max(top, halfHeight + 1);
        right = Math.Min(right, width - halfWidth - 2);
        bottom = Math.Min(bottom, height - halfHeight - 2);
        if (left > right || top > bottom || count <= 0)
            return [];

        // Sums over the pattern of the gradient products, first along the rows, then down the columns.
        int rowFirst = top - halfHeight;
        int rowLast = bottom + halfHeight;
        int columns = right - left + 1;
        int rows = rowLast - rowFirst + 1;
        var rowXX = new float[rows * columns];
        var rowXY = new float[rows * columns];
        var rowYY = new float[rows * columns];
        float[] pixels = image.Pixels;
        int span = 2 * halfWidth + 1;
        Parallel.For(0, rows, r =>
        {
            int y = rowFirst + r;
            int first = left - halfWidth;
            int last = right + halfWidth;
            var gxx = new float[last - first + 1];
            var gxy = new float[gxx.Length];
            var gyy = new float[gxx.Length];
            for (int x = first; x <= last; x++)
            {
                int i = y * width + x;
                float gx = (pixels[i + 1] - pixels[i - 1]) / 2;
                float gy = (pixels[i + width] - pixels[i - width]) / 2;
                gxx[x - first] = gx * gx;
                gxy[x - first] = gx * gy;
                gyy[x - first] = gy * gy;
            }

            double xx = 0, xy = 0, yy = 0;
            for (int k = 0; k < span - 1; k++)
            {
                xx += gxx[k];
                xy += gxy[k];
                yy += gyy[k];
            }

            for (int c = 0; c < columns; c++)
            {
                xx += gxx[c + span - 1];
                xy += gxy[c + span - 1];
                yy += gyy[c + span - 1];
                rowXX[r * columns + c] = (float)xx;
                rowXY[r * columns + c] = (float)xy;
                rowYY[r * columns + c] = (float)yy;
                xx -= gxx[c];
                xy -= gxy[c];
                yy -= gyy[c];
            }
        });

        int centreRows = bottom - top + 1;
        var strength = new float[centreRows * columns];
        float pixelCount = span * (2 * halfHeight + 1);
        int height2 = 2 * halfHeight + 1;
        Parallel.For(0, columns, c =>
        {
            double xx = 0, xy = 0, yy = 0;
            for (int k = 0; k < height2 - 1; k++)
            {
                xx += rowXX[k * columns + c];
                xy += rowXY[k * columns + c];
                yy += rowYY[k * columns + c];
            }

            for (int r = 0; r < centreRows; r++)
            {
                int add = (r + height2 - 1) * columns + c;
                xx += rowXX[add];
                xy += rowXY[add];
                yy += rowYY[add];
                double trace = xx + yy;
                double difference = xx - yy;
                strength[r * columns + c] = (float)((trace - Math.Sqrt(difference * difference + 4 * xy * xy)) / 2 / pixelCount);
                int remove = r * columns + c;
                xx -= rowXX[remove];
                xy -= rowXY[remove];
                yy -= rowYY[remove];
            }
        });

        // The best of each cell, then the strongest of those that keep their distance.
        int cell = Math.Max((int)(minDistance / 2), 1);
        var cellBest = new List<FeatureCandidate>();
        for (int cy = 0; cy < centreRows; cy += cell)
        {
            for (int cx = 0; cx < columns; cx += cell)
            {
                FeatureCandidate best = default;
                bool any = false;
                for (int r = cy; r < Math.Min(cy + cell, centreRows); r++)
                {
                    for (int c = cx; c < Math.Min(cx + cell, columns); c++)
                    {
                        float value = strength[r * columns + c];
                        if (!any || value > best.Strength)
                        {
                            best = new FeatureCandidate(left + c, top + r, value);
                            any = true;
                        }
                    }
                }

                if (any)
                    cellBest.Add(best);
            }
        }

        cellBest.Sort((a, b) => b.Strength.CompareTo(a.Strength));
        var chosen = new List<FeatureCandidate>(count);
        double distance2 = minDistance * minDistance;
        foreach (FeatureCandidate candidate in cellBest)
        {
            if (chosen.Count >= count)
                break;

            bool near = false;
            foreach (FeatureCandidate other in chosen)
            {
                long dx = candidate.X - other.X;
                long dy = candidate.Y - other.Y;
                if (dx * dx + dy * dy < distance2)
                {
                    near = true;
                    break;
                }
            }

            if (!near)
                chosen.Add(candidate);
        }

        return chosen;
    }
}
