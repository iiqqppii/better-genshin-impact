using System;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal static class ServantBondDetector
{
    // CaptureContent 已归一到 1080p。水平段覆盖 [810,1110)，满契时左侧两条斜边在 x≈803 相接。
    private const int Left = 803, Right = 1110;
    private const int Shoulder = 810 - Left;
    private const int Width = Right - Left;
    private const int LowBondWidth = 37;
    private static readonly Scalar LowerRgb = new(252, 120, 120);
    private static readonly Scalar UpperRgb = new(255, 160, 160);
    private static readonly int[] RingOffsets = BuildRingOffsets();

    // 1080p 实测：从零契连续触发专武，25%、50%、75% 的水平段分别为 30、70、110px。
    // 右端斜角占 10px。无色带时没有斜角补偿，铺满两端时另行判断。
    private static double ToPercent(double width) => width <= 0 ? 0 : (width + 10) * 25 / 40;

    public static bool IsLow(double? bond) => bond <= ToPercent(LowBondWidth);

    internal sealed class Buffers : IDisposable
    {
        internal readonly Mat Rgb = new(), Mask = new(), Icon = new();

        public void Dispose()
        {
            Rgb.Dispose();
            Mask.Dispose();
            Icon.Dispose();
        }
    }

    public static double? Read(Mat image, bool red)
    {
        using var buffers = new Buffers();
        return Read(image, red, buffers);
    }

    internal static double? Read(Mat image, bool red, Buffers buffers)
    {
        using var crop = new Mat(image, new Rect(Left, 998, Width, 23));
        var rgb = buffers.Rgb;
        var mask = buffers.Mask;
        Cv2.CvtColor(crop, rgb, ColorConversionCodes.BGR2RGB);
        // 只在 OpenCV 新建的连续输出上取 Span，原始截图可能有行间填充或是 BGRA。
        var pixels = rgb.AsSpan<Vec3b>();
        var color = IconColor(image, buffers.Icon);
        if (color is { } c)
        {
            // 图标内部和细线的混色程度不同。放宽亮度容差，保留红色相对绿、蓝的优势。
            Cv2.InRange(rgb, new Scalar(Math.Max(195, c.Item0 - 38), c.Item1 - 36, c.Item2 - 46),
                new Scalar(c.Item0 + 38, c.Item1 + 36, c.Item2 + 46), mask);
            var matches = mask.AsSpan<byte>();
            for (int i = 0; i < matches.Length; i++)
            {
                if (matches[i] == 0) continue;
                var p = pixels[i];
                if (p.Item0 - p.Item1 < 55 || p.Item0 - p.Item2 < 40)
                    matches[i] = 0;
            }
            var calibrated = Measure(matches, pixels);
            // 已看到色带但双条不一致时，不能再用窄色域截出一对更短的契条。
            if (calibrated != 0) return calibrated;
        }
        // 图标与契条可能受不同特效影响。固定色也必须通过双条校验。
        Cv2.InRange(rgb, LowerRgb, UpperRgb, mask);
        double? measured = Measure(mask.AsSpan<byte>());
        if (measured != 0) return measured;

        // 图标仍在、出现单边色带或血条不可见时，不能把识别失败当成空契放 Q。
        if (color != null) return null;
        var pixel = pixels[12 * Width + 814 - Left];
        bool health = red || pixel.Item1 >= 155 && pixel.Item2 < 125 &&
            (pixel.Item1 > pixel.Item0 || pixel.Item0 >= 200);
        return health ? 0 : null;
    }

    private static double? Measure(ReadOnlySpan<byte> mask, ReadOnlySpan<Vec3b> calibrated = default)
    {
        Span<int> upper = stackalloc int[Width];
        Span<int> lower = stackalloc int[Width];
        for (int x = 0; x < Width; x++)
        {
            // 水平段刚铺满时约为 194%。拐角从 x=810 开始内收一行，此后逐列沿斜边采样。
            int inset = Math.Max(0, Shoulder + 1 - x);
            upper[x] = Height(mask, x, inset, 7 + inset);
            lower[x] = Height(mask, x, 16 - inset, 23 - inset);
        }

        var top = Band(upper);
        var bottom = Band(lower);
        if (top == null && bottom == null) return 0;

        const int tolerance = 2; // 缩放和边缘混色允许两像素误差
        if (top is not { } a || bottom is not { } b || a.End < Width - 4 || b.End < Width - 4 ||
            Math.Abs(a.Start - b.Start) > tolerance || Math.Abs(a.End - b.End) > tolerance ||
            Math.Abs(a.Length - b.Length) > tolerance) return null;

        // 贯穿中间或同时向上下外侧溢出的火焰块不构成契条。
        int filled = 0, overflow = 0;
        for (int x = Math.Max(a.Start, b.Start); x < Math.Min(a.End, b.End); x++)
        {
            if (Height(mask, x, 8, 15) >= 3) filled++;
            if (mask[x] != 0 && mask[22 * Width + x] != 0) overflow++;
        }
        if (filled > Math.Max(2, a.Length * 0.1) || overflow > a.Length * 0.25) return null;

        // 尖端不足完整的色带厚度，允许一列混色。只有上下两条都到达尖端才记满契。
        if (a.Start <= 1 && b.Start <= 1) return 200;

        double upperWidth = a.Length, lowerWidth = b.Length;
        if (!calibrated.IsEmpty)
        {
            // 在相同的窗口分别测量上下边缘，任意一条被特效拉长都不视为增契。
            int edge = (a.End + b.End) / 2 - (int)Math.Round((a.Length + b.Length) / 2);
            upperWidth = RefineWidth(calibrated, edge, a.End, 2, 4) ?? upperWidth;
            lowerWidth = RefineWidth(calibrated, edge, b.End, 18, 21) ?? lowerWidth;
            if (Math.Abs(upperWidth - lowerWidth) > tolerance) return null;
        }
        return ToPercent((upperWidth + lowerWidth) / 2);
    }

    // 两条线的起点已相互印证。只在边缘附近按红绿差估算覆盖率，减少混色引起的跳变。
    private static double? RefineWidth(ReadOnlySpan<Vec3b> rgb, int edge, int end, int firstRow, int endRow)
    {
        const int radius = 4, sample = 3;
        if (edge < Shoulder + radius + sample || edge + radius + sample > end) return null;

        double Redness(ReadOnlySpan<Vec3b> pixels, int x)
        {
            int sum = 0;
            for (int y = firstRow; y < endRow; y++)
            {
                var p = pixels[y * Width + x];
                sum += p.Item0 - p.Item1;
            }
            return (double)sum / (endRow - firstRow);
        }

        double outside = 0, inside = 0;
        for (int i = 0; i < sample; i++)
        {
            outside += Redness(rgb, edge - radius - 1 - i) / sample;
            inside += Redness(rgb, edge + radius + i) / sample;
        }
        if (inside - outside < 25) return null;
        double result = end - edge - radius;
        for (int x = edge - radius; x < edge + radius; x++)
            result += Math.Clamp((Redness(rgb, x) - outside) / (inside - outside), 0, 1);
        return result;
    }

    private static int Height(ReadOnlySpan<byte> mask, int x, int first, int end)
    {
        int count = 0;
        for (int y = first; y < end; y++)
            if (mask[y * Width + x] != 0) count++;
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
            int start = end, height = 0, covered = 0;
            for (int x = end - 1; x >= 0; x--)
            {
                int h = heights[x];
                // 允许条内有一两个缺色的像素，不能把缺口当成左端点。
                if (h < 2)
                {
                    if (start - x > 2) break;
                    continue;
                }
                start = x;
                covered++;
                if (++counts[h] > counts[height]) height = h;
            }
            if (covered >= 6 && covered >= (end - start) * 0.85)
            {
                // 用最常见的厚度计算面积，避免单个亮点把整条的分母从 4 抬到 5。
                int area = 0;
                for (int h = 2; h < counts.Length; h++) area += counts[h] * Math.Min(h, height);
                // 主体厚度变化不代表整条变短，面积只用于不足一像素的修正。
                double loss = Math.Min(1, covered - (double)area / height);
                return (start, end, end - start - loss);
            }
            end = start;
        }
        return null;
    }

    // 固定的 16 个方向、每方向 5 个采样点，不必逐帧重算三角函数和取整。
    private static int[] BuildRingOffsets()
    {
        var offsets = new int[16 * 5];
        for (int i = 0; i < 16; i++)
        {
            double angle = i * Math.PI / 8;
            for (int radius = 14; radius <= 18; radius++)
            {
                int y = 19 + (int)Math.Round(Math.Sin(angle) * radius);
                int x = 19 + (int)Math.Round(Math.Cos(angle) * radius);
                offsets[i * 5 + radius - 14] = y * 39 + x;
            }
        }
        return offsets;
    }

    // 右上角禁疗图标。外圈只验证图标是否存在，采色严格限制在半径 11px 的内部。
    private static Vec3b? IconColor(Mat image, Mat icon)
    {
        using var crop = new Mat(image, new Rect(1092 - 19, 967 - 19, 39, 39));
        Cv2.CvtColor(crop, icon, ColorConversionCodes.BGR2RGB);
        var pixels = icon.AsSpan<Vec3b>();
        int arcs = 0;
        for (int i = 0; i < RingOffsets.Length; i += 5)
        {
            for (int j = 0; j < 5; j++)
            {
                var p = pixels[RingOffsets[i + j]];
                if (p.Item0 < 105 || p.Item0 - p.Item1 < 35) continue;
                arcs++;
                break;
            }
        }
        if (arcs < 12) return null;

        Span<byte> r = stackalloc byte[23 * 23];
        Span<byte> g = stackalloc byte[23 * 23];
        Span<byte> b = stackalloc byte[23 * 23];
        int count = 0, left = 0, right = 0, top = 0, bottom = 0;
        for (int y = -11; y <= 11; y++)
        for (int x = -11; x <= 11; x++)
        {
            if (x * x + y * y > 121) continue;
            var p = pixels[(19 + y) * 39 + 19 + x];
            if (p.Item0 < 195 || p.Item1 is < 80 or > 185 || p.Item2 is < 80 or > 185 ||
                Math.Abs(p.Item1 - p.Item2) > 28 || p.Item0 - Math.Max(p.Item1, p.Item2) < 55) continue;
            if (Math.Abs(y) <= 3 && x <= -6) left++;
            if (Math.Abs(y) <= 3 && x >= 6) right++;
            if (Math.Abs(x) <= 3 && y <= -6) top++;
            if (Math.Abs(x) <= 3 && y >= 6) bottom++;
            r[count] = p.Item0;
            g[count] = p.Item1;
            b[count++] = p.Item2;
        }
        // 外圈容易被特效染暗，额外核对十字的四个方向，避免把色块当图标。
        if (count is < 30 or > 320 || left < 6 || right < 6 || top < 6 || bottom < 6) return null;
        r[..count].Sort();
        g[..count].Sort();
        b[..count].Sort();
        return new Vec3b(r[count / 2], g[count / 2], b[count / 2]);
    }
}
