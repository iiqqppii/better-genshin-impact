using System;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

// 复制原版 ArlecchinoBondDetector 的取色范围，独立换算 0~200% 契量。
internal static class ServantBondDetector
{
    private static readonly Scalar LowerRgb = new(252, 120, 120);
    private static readonly Scalar UpperRgb = new(255, 160, 160);

    public static double? Read(Mat image, bool red)
    {
        using var crop = new Mat(image, new Rect(800, 1000, 320, 20));
        using var rgb = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(crop, rgb, ColorConversionCodes.BGR2RGB);
        Cv2.InRange(rgb, LowerRgb, UpperRgb, mask);
        Span<int> heights = stackalloc int[320];
        heights.Clear();
        for (int y = 0; y < mask.Rows; y++)
            for (int x = 0; x < mask.Cols; x++)
                if (mask.At<byte>(y, x) != 0) heights[x]++;
        double percent = ServantObservation.Measure(heights);
        // 只有血条确实在场时，缺少契条才等于空契。兼容满血绿条和半血黄条。
        var pixel = rgb.At<Vec3b>(10, 14);
        bool health = red || pixel.Item1 >= 155 && pixel.Item2 < 125 &&
            (pixel.Item1 > pixel.Item0 || pixel.Item0 >= 200);
        return percent > 0 || health ? percent : null;
    }
}
