using System;
using BetterGenshinImpact.GameTask.AutoFight;
using OpenCvSharp;
using Xunit;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class ArlecchinoBondDetectorTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(33, 30)]
    [InlineData(110, 100)]
    [InlineData(220, 200)]
    public void ProjectionMeasuresPercentageOfMaxHp(int width, int expected)
    {
        var columns = new int[220];
        Array.Fill(columns, 4 * 255, 220 - width, width);
        Assert.Equal(expected, ArlecchinoBondDetector.MeasureProjection(columns));
    }

    [Fact]
    public void ProjectionIgnoresShortGapsAndIsolatedColumns()
    {
        var columns = new int[220];
        Array.Fill(columns, 4 * 255, 110, 110);
        columns[150] = columns[151] = 0;
        columns[107] = 3 * 255;
        Assert.Equal(100, ArlecchinoBondDetector.MeasureProjection(columns));
    }

    [Fact]
    public void ProjectionWeightsPartialEdgeAndSelectsWidestBand()
    {
        var columns = new int[220];
        Array.Fill(columns, 4 * 255, 10, 20);
        Array.Fill(columns, 4 * 255, 192, 28);
        columns[192] = 2 * 255;
        Assert.Equal(25, ArlecchinoBondDetector.MeasureProjection(columns));
    }

    [Fact]
    public void ProjectionRejectsSingleRowAndShortSpecks()
    {
        var columns = new int[220];
        Array.Fill(columns, 255);
        Array.Fill(columns, 4 * 255, 0, 5);
        columns[^1] = 10 * 255;
        Assert.Equal(0, ArlecchinoBondDetector.MeasureProjection(columns));
    }

    [Theory]
    [InlineData(1920, 1080, 950, 1005, 110)]
    [InlineData(2560, 1080, 1270, 1005, 110)]
    [InlineData(960, 540, 475, 503, 55)]
    public void MeasuresBgrBandAtBottomCenter(int width, int height, int x, int y, int bandWidth)
    {
        using var image = new Mat(height, width, MatType.CV_8UC3, Scalar.All(0));
        Cv2.Rectangle(image, new Rect(x, y, bandWidth, 4), new Scalar(140, 144, 255), -1);
        Assert.Equal(100d, ArlecchinoBondDetector.MeasurePercent(image));
    }

    [Theory]
    [InlineData(1920, 1080, 1112, 38)]
    [InlineData(1280, 720, 740, 25)]
    [InlineData(2560, 1080, 1432, 38)]
    public void WideHudTracksFirstWeaponProcAndSubsequentDecreases(int width, int height, int right, int procWidth)
    {
        using var image = new Mat(height, width, MatType.CV_8UC4, Scalar.All(0));
        var y = height - (int)Math.Round(75 * height / 1080d);
        Assert.Equal(0d, ArlecchinoBondDetector.MeasurePercent(image));
        foreach (var percent in new[] { 25, 200, 185, 170, 100, 30, 25 })
        {
            image.SetTo(Scalar.All(0));
            int length = (int)Math.Round(procWidth * percent / 25d);
            Cv2.Rectangle(image, new Rect(right - length, y, length, 3), new Scalar(140, 144, 255, 255), -1);
            Assert.InRange(ArlecchinoBondDetector.MeasurePercent(image)!.Value, percent - 0.5, percent + 0.5);
        }
    }

    [Theory]
    [InlineData(1920, 1080, 808, 1009)]
    [InlineData(1280, 720, 539, 673)]
    [InlineData(2560, 1080, 1128, 1009)]
    public void RedBloodTracksHudScaleAndRejectsBondColor(int width, int height, int x, int y)
    {
        using var image = new Mat(height, width, MatType.CV_8UC3, Scalar.All(0));
        image.Set(y, x, new Vec3b(140, 144, 255));
        Assert.False(ArlecchinoBondDetector.IsRedBlood(image));
        image.Set(y, x, new Vec3b(90, 90, 255));
        Assert.True(ArlecchinoBondDetector.IsRedBlood(image));
    }

    [Fact]
    public void InvalidFrameIsDistinctFromEmptyBand()
    {
        using var blank = new Mat(1080, 1920, MatType.CV_8UC4, Scalar.All(0));
        using var invalid = new Mat();
        Assert.Null(ArlecchinoBondDetector.MeasurePercent(invalid));
        Assert.Equal(0d, ArlecchinoBondDetector.MeasurePercent(blank));
    }
}
