using System;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal static class ServantBondDetector
{
    // CaptureContent 已归一到 1080p。横条在右侧斜角之前结束，斜角不计入长度。
    private const int Left = 810, Right = 1110;
    private const int Width = Right - Left;
    private static readonly Scalar LowerRgb = new(252, 120, 120);
    private static readonly Scalar UpperRgb = new(255, 160, 160);

    public static double? Read(Mat image, bool red)
    {
        using var crop = new Mat(image, new Rect(Left, 998, Width, 23));
        using var rgb = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(crop, rgb, ColorConversionCodes.BGR2RGB);
        var color = IconColor(image);
        if (color is { } c)
        {
            // 仅用于本帧。图标消失后不沿用上次采色。
            Cv2.InRange(rgb, new Scalar(c.Item0 - 14, c.Item1 - 16, c.Item2 - 16),
                new Scalar(c.Item0 + 14, c.Item1 + 16, c.Item2 + 16), mask);
            var calibrated = Measure(mask);
            if (calibrated > 0) return calibrated;
        }
        // 图标与契条可能受不同特效影响。固定色也必须通过双条校验。
        Cv2.InRange(rgb, LowerRgb, UpperRgb, mask);
        double? measured = Measure(mask);
        if (measured != 0) return measured;

        // 图标仍在、出现单边色带或血条不可见时，不能把识别失败当成空契放 Q。
        if (color != null) return null;
        var pixel = rgb.At<Vec3b>(12, 814 - Left);
        bool health = red || pixel.Item1 >= 155 && pixel.Item2 < 125 &&
            (pixel.Item1 > pixel.Item0 || pixel.Item0 >= 200);
        return health ? 0 : null;
    }

    private static double? Measure(Mat mask)
    {
        Span<int> upper = stackalloc int[Width];
        Span<int> lower = stackalloc int[Width];
        for (int x = 0; x < Width; x++)
        {
            upper[x] = Height(mask, x, 0, 7);   // y = 998..1004
            lower[x] = Height(mask, x, 16, 23); // y = 1014..1020
        }

        var top = Band(upper);
        var bottom = Band(lower);
        if (top == null && bottom == null) return 0;

        if (top is not { } a || bottom is not { } b || a.End < Width - 4 || b.End < Width - 4 ||
            Math.Abs(a.Start - b.Start) > 3 || Math.Abs(a.End - b.End) > 3 ||
            Math.Abs(a.Length - b.Length) > 3) return null;

        // 两条之间应是血量或数字。贯穿中间的同色火焰块不构成契条。
        int filled = 0;
        for (int x = Math.Max(a.Start, b.Start); x < Math.Min(a.End, b.End); x++)
            if (Height(mask, x, 8, 15) >= 3) filled++;
        if (filled > Math.Max(2, a.Length * 0.1)) return null;

        return Math.Min(200, (a.Length + b.Length) / 2 * 200 / 220);
    }

    private static int Height(Mat mask, int x, int first, int end)
    {
        int count = 0;
        for (int y = first; y < end; y++)
            if (mask.At<byte>(y, x) != 0) count++;
        return count;
    }

    // 从右端找连续色带。单行高光、短噪点不计，远离右端的孤立色带不参与长度累加。
    private static (int Start, int End, double Length)? Band(ReadOnlySpan<int> heights)
    {
        Span<int> counts = stackalloc int[8]; // 每列最多采样 7 行
        int end = heights.Length;
        while (end > 0)
        {
            if (heights[end - 1] < 2) { end--; continue; }
            counts.Clear();
            int start = end, height = 0;
            while (start > 0 && heights[start - 1] >= 2)
            {
                int h = heights[--start];
                if (++counts[h] > counts[height]) height = h;
            }
            if (end - start >= 6)
            {
                // 用最常见的厚度计算面积，避免单个亮点把整条的分母从 4 抬到 5。
                int area = 0;
                for (int h = 2; h < counts.Length; h++) area += counts[h] * Math.Min(h, height);
                return (start, end, (double)area / height);
            }
            end = start;
        }
        return null;
    }

    // 右上角禁疗图标。外圈只验证图标是否存在，采色严格限制在半径 11px 的内部。
    private static Vec3b? IconColor(Mat image)
    {
        using var crop = new Mat(image, new Rect(1092 - 19, 967 - 19, 39, 39));
        using var icon = new Mat();
        Cv2.CvtColor(crop, icon, ColorConversionCodes.BGR2RGB);
        int arcs = 0;
        for (int i = 0; i < 16; i++)
        {
            double angle = i * Math.PI / 8;
            for (int radius = 14; radius <= 18; radius++)
            {
                var p = icon.At<Vec3b>(19 + (int)Math.Round(Math.Sin(angle) * radius),
                    19 + (int)Math.Round(Math.Cos(angle) * radius));
                if (p.Item0 < 140 || p.Item0 - Math.Max(p.Item1, p.Item2) < 65) continue;
                arcs++;
                break;
            }
        }
        if (arcs < 12) return null;

        Span<byte> r = stackalloc byte[23 * 23];
        Span<byte> g = stackalloc byte[23 * 23];
        Span<byte> b = stackalloc byte[23 * 23];
        int count = 0;
        for (int y = -11; y <= 11; y++)
        for (int x = -11; x <= 11; x++)
        {
            if (x * x + y * y > 121) continue;
            var p = icon.At<Vec3b>(19 + y, 19 + x);
            if (p.Item0 < 195 || p.Item1 is < 80 or > 185 || p.Item2 is < 80 or > 185 ||
                Math.Abs(p.Item1 - p.Item2) > 28 || p.Item0 - Math.Max(p.Item1, p.Item2) < 55) continue;
            r[count] = p.Item0;
            g[count] = p.Item1;
            b[count++] = p.Item2;
        }
        if (count is < 30 or > 320) return null;
        r[..count].Sort();
        g[..count].Sort();
        b[..count].Sort();
        return new Vec3b(r[count / 2], g[count / 2], b[count / 2]);
    }
}
