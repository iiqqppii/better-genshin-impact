using System;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoFight;

internal static class ArlecchinoBondDetector
{
    private static readonly Scalar LowerBgr = new(120, 120, 252, 0);
    private static readonly Scalar UpperBgr = new(160, 160, 255, 255);

    // 与 CombatHealthDetector 的红血小区域取色相同，按底边中心缩放，兼容低于 1080p 的截图。
    internal static bool IsRedBlood(Mat image)
    {
        var scale = Math.Min(image.Width / 1920d, image.Height / 1080d);
        var size = Math.Max(1, (int)Math.Round(3 * scale));
        var x = image.Width / 2 - (int)Math.Round(152 * scale);
        var y = image.Height - (int)Math.Round(71 * scale);
        if (x < 0 || y < 0 || x + size > image.Width || y + size > image.Height) return false;
        using var crop = new Mat(image, new Rect(x, y, size, size));
        using var mask = new Mat();
        Cv2.InRange(crop, new Scalar(89, 90, 255, 0), new Scalar(90, 91, 255, 255), mask);
        return Cv2.CountNonZero(mask) > 0;
    }

    // 调用方先确认战斗 HUD 可见。读不到有效图像时返回 null，只有可读画面没有色带才返回 0。
    internal static double? MeasurePercent(Mat image)
    {
        if (image.Empty() || (image.Type() != MatType.CV_8UC3 && image.Type() != MatType.CV_8UC4))
            return null;

        // 契条从血条右端向左增长。原框只到 x=1060，零契首次触发的短色带可能整段落在框外。
        var scale = Math.Min(image.Width / 1920d, image.Height / 1080d);
        var half = (int)Math.Round(160 * scale);
        var rect = new Rect(image.Width / 2 - half,
            image.Height - (int)Math.Round(80 * scale),
            2 * half, (int)Math.Round(20 * scale));
        if (rect.Width < 6 || rect.Height < 2)
            return null;

        using var crop = new Mat(image, rect);
        using var mask = new Mat();
        using var projection = new Mat();
        Cv2.InRange(crop, LowerBgr, UpperBgr, mask);
        Cv2.Reduce(mask, projection, 0, ReduceTypes.Sum, MatType.CV_32S);
        return MeasureProjection(projection.AsSpan<int>(), (int)Math.Round(220 * scale));
    }

    // 每列的掩码和为 255 × 有效像素数。至少六列各有两像素，拒绝单行高亮和孤立噪声。
    internal static double MeasureProjection(ReadOnlySpan<int> sums, int referenceWidth = 0)
    {
        const int minColumn = 2 * 255;
        double longest = 0;
        var right = 0;
        for (var x = 0; x + 1 < sums.Length;)
        {
            if (sums[x] < minColumn || sums[x + 1] < minColumn)
            {
                x++;
                continue;
            }

            var start = x;
            var end = x;
            var columns = 0;
            var total = 0;
            // 允许最多两列连续缺口，保留色带完整长度。
            for (; x < sums.Length && x - end <= 3; x++)
            {
                if (sums[x] < minColumn)
                    continue;
                // 缺口之后至少重新出现两列，孤立亮点不能把边界向外移动。
                if (x > end + 1 && (x + 1 == sums.Length || sums[x + 1] < minColumn))
                    continue;
                end = x;
                total += sums[x];
                columns++;
            }

            var width = end - start + 1;
            if (columns < 6 || columns * 4 < width * 3)
                continue;

            // 用内部有效列的平均高度给左右边缘加权，内部断列不改变契量。
            var height = (double)(total - sums[start] - sums[end]) / (columns - 2);
            var length = width - 2 + Math.Min(1, sums[start] / height) + Math.Min(1, sums[end] / height);
            if (length <= longest) continue;
            longest = length;
            right = end + 1;
        }

        if (longest == 0) return 0;
        // 保留旧布局的 220px 标尺。更宽的居中血条按色带右端距中心的两倍换算，
        // 避免满契时截顶、连续消耗后仍读成 200%。
        var fullWidth = referenceWidth == 0 ? sums.Length : Math.Max(referenceWidth, 2 * right - sums.Length);
        return Math.Min(200, longest * 200 / fullWidth);
    }

    // 保留既有取色与参数方向：QiKong 越大，越靠血条左侧取样，要求的契量越高。
    public static bool HasBond(Mat image, int qiKong)
    {
        var width = Math.Clamp(220 - Math.Clamp(qiKong, 0, 220), 1, 220);
        using var crop = new Mat(image, new Rect(840, 1000, width, 20));
        using var mask = new Mat();
        Cv2.InRange(crop, LowerBgr, UpperBgr, mask);
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids,
            PixelConnectivity.Connectivity4, MatType.CV_32S);

        // 连续色带本身就能证明有契；不能要求它断成两块，更不能把两个散点当作有契。
        var minWidth = Math.Min(6, width);
        var minArea = Math.Min(12, width * 2);
        for (var label = 1; label < count; label++)
        {
            if (stats.At<int>(label, (int)ConnectedComponentsTypes.Width) >= minWidth &&
                stats.At<int>(label, (int)ConnectedComponentsTypes.Area) >= minArea)
            {
                return true;
            }
        }

        return false;
    }
}
