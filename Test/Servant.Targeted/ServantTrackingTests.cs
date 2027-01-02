using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using OpenCvSharp;
using Xunit;

namespace ServantTargeted;

public class ServantTrackingTests
{
    // 同一条后台采样流跨过动作和 TXT 检查。用 10 ms 步进模拟读屏及战斗线程。
    private sealed class Run(string normal)
    {
        public readonly ServantObservation Tracker = new();
        public readonly List<(Button, Stroke)> Keys = [];
        private ServantCombat? _combat;
        public ServantCombat Combat => _combat ??= new(new ServantOptions(
            ServantScript.Parse("wait(0.1)"), ServantScript.Parse(normal), ServantScript.Parse(normal),
            ServantScript.Parse(ServantScript.Search), false, 60, 5, 400, 135),
            (button, stroke) => Keys.Add((button, stroke)));

        public long Now;
        public SkillCdState Skill = SkillCdState.Cooldown;
        public ServantFrame Read(double? bond = 80) =>
            Tracker.Observe(Now, bond, false, Skill, BurstReadyState.Unknown);

        public Checkpoint Advance(int duration, double? bond = 80)
        {
            for (int i = 0; i < duration; i += 10)
            {
                Now += 10;
                var result = Combat.Tick(Now, Read(bond));
                if (result != Checkpoint.None) return result;
            }
            return Checkpoint.None;
        }

        public void Start()
        {
            Assert.Equal(Checkpoint.OpeningComplete, Advance(110));
            Assert.Equal(Checkpoint.None, Advance(20));
            Assert.Equal(Phase.Normal, Combat.Current);
        }
    }

    [Fact]
    public void OverTenSecondsWithChangesNeverStopsOrChecks()
    {
        var run = new Run("w(12)");
        run.Start();
        for (int i = 0; i < 11; i++)
            Assert.Equal(Checkpoint.None, run.Advance(1000, i % 2 == 0 ? 70 : 80));
        Assert.Equal(Phase.Normal, run.Combat.Current);
        Assert.Equal((Button.W, Stroke.Down), Assert.Single(run.Keys));
        Assert.Equal(Checkpoint.None, run.Advance(1000, 80));
        Assert.Equal(new[] { (Button.W, Stroke.Down), (Button.W, Stroke.Up), (Button.W, Stroke.Down) }, run.Keys);
    }

    [Fact]
    public void QuietWindowIsLatchedUntilUnitEndsEvenIfBondChangesLater()
    {
        var run = new Run("w(2)");
        run.Start();
        Assert.Equal(Checkpoint.None, run.Advance(1500));
        Assert.Equal((Button.W, Stroke.Down), Assert.Single(run.Keys));
        Assert.Equal(Checkpoint.None, run.Advance(490, 65));
        Assert.Equal(Checkpoint.Quiet, run.Advance(10, 65));
        Assert.Equal((Button.W, Stroke.Up), run.Keys.Last());
        Assert.Equal(Phase.Main, run.Combat.Current);
        run.Now += 1600;
        Assert.Equal(Checkpoint.None, run.Advance(20, 65));
        Assert.Equal(Phase.Normal, run.Combat.Current);
        Assert.Equal((Button.W, Stroke.Down), run.Keys.Last());
    }

    [Theory]
    [InlineData(60)]
    [InlineData(86)]
    [InlineData(105)]
    public void EitherDirectionRestartsTimerBeforeThreshold(double next)
    {
        var run = new Run("a(2)");
        run.Start();
        Assert.Equal(Checkpoint.None, run.Advance(1400));
        Assert.Equal(Checkpoint.None, run.Advance(600, next));
        Assert.Equal(Phase.Normal, run.Combat.Current);
        Assert.Equal(Checkpoint.Quiet, run.Advance(2000, next));
    }

    [Fact]
    public void ShortUnitsShareOneWindowButDoNotBorrowTimeFromOpeningOrCheck()
    {
        var run = new Run("a(0.2)");
        Assert.Equal(Checkpoint.OpeningComplete, run.Advance(110));
        for (int i = 0; i < 200; i++) { run.Now += 10; run.Read(); }
        Assert.Equal(Checkpoint.None, run.Advance(20));
        long start = run.Now;
        Assert.Equal(Checkpoint.None, run.Advance(1490));
        Assert.Equal(Checkpoint.None, run.Advance(10));
        Assert.Equal((Button.A, Stroke.Down), run.Keys.Last());
        // 单元间不插入调度等待，第八个 200ms 单元结束后交接。
        Assert.Equal(Checkpoint.Quiet, run.Advance(100));
        Assert.Equal(1600, run.Now - start);
        Assert.Equal(8, run.Keys.Count(k => k == (Button.A, Stroke.Up)));
    }

    [Fact]
    public void UnreadableFramesDoNotCountAsQuietOrZero()
    {
        var run = new Run("s(2)");
        run.Start();
        Assert.Equal(Checkpoint.None, run.Advance(1300));
        Assert.Equal(Checkpoint.None, run.Advance(200, null));
        Assert.Equal(Checkpoint.None, run.Advance(500));
        Assert.Equal(Phase.Normal, run.Combat.Current);
        Assert.Equal(0, run.Read().Decreases);
    }

    [Theory]
    [InlineData(29)]
    [InlineData(80)]
    public void ProbeSearchAndHighAttackDoNotUseNormalWindow(double bond)
    {
        var run = new Run("w(2)") { Skill = SkillCdState.Ready };
        Assert.Equal(bond == 29 ? Checkpoint.None : Checkpoint.OpeningComplete, run.Advance(110, bond));
        Assert.Equal(Checkpoint.Miss, run.Advance(5000, bond));
        run.Skill = SkillCdState.Cooldown;
        Assert.Equal(Checkpoint.None, run.Advance(1500, bond));
        Assert.Equal(Phase.Normal, run.Combat.Current);
        Assert.Equal(Checkpoint.Quiet, run.Advance(600, bond));
    }

    [Fact]
    public void LateGainRecoveredAfterBriefMissingSamplesStillReleasesSkill()
    {
        var run = new Run("w(2)") { Skill = SkillCdState.Ready };
        Assert.Equal(Checkpoint.OpeningComplete, run.Advance(110, 50));
        Assert.Equal(Checkpoint.None, run.Advance(1600, 50));
        Assert.Equal(Phase.High, run.Combat.Current);
        Assert.Equal(Checkpoint.None, run.Advance(400, null));
        Assert.Equal(Checkpoint.None, run.Advance(20, 75));
        Assert.Single(run.Keys.Where(k => k.Item1 == Button.Skill));
        Assert.False(run.Combat.WeaponAvailable(run.Now));
    }

    [Theory]
    [InlineData(190)]
    [InlineData(199)]
    public void ProbeReachingFullStartsCooldownOnFirstFullFrame(double before)
    {
        var run = new Run("w(2)") { Skill = SkillCdState.Ready };
        Assert.Equal(Checkpoint.OpeningComplete, run.Advance(110, before));
        run.Advance(500, before);
        Assert.Contains((Button.Attack, Stroke.Down), run.Keys);
        long gainedAt = run.Now + 10;
        run.Advance(300, 200);
        Assert.Equal(gainedAt, run.Read(200).WeaponGainAt);
        Assert.False(run.Combat.WeaponAvailable(gainedAt + 14999));
        Assert.True(run.Combat.WeaponAvailable(gainedAt + 15000));
        Assert.DoesNotContain((Button.S, Stroke.Down), run.Keys);
        Assert.Equal(3, run.Keys.Count(k => k == (Button.Skill, Stroke.Press)));
    }

    [Fact]
    public void FullWithoutARiseDoesNotTriggerWeapon()
    {
        var run = new Run("w(2)") { Skill = SkillCdState.Ready };
        Assert.Equal(Checkpoint.OpeningComplete, run.Advance(110, 200));
        run.Advance(1600, 200);
        Assert.Equal(Phase.High, run.Combat.Current);
        Assert.True(run.Combat.WeaponAvailable(run.Now));
        Assert.Null(run.Read(200).WeaponGainAt);
    }

    [Fact]
    public void SplitRiseToFullKeepsFirstFullTimeThroughDebounce()
    {
        var tracker = new ServantObservation();
        ServantFrame Read(long time, double value) =>
            tracker.Observe(time, value, false, SkillCdState.Ready, BurstReadyState.Unknown);
        Read(0, 175);
        Read(10, 190);
        Read(20, 190);
        Assert.Equal(30L, Read(30, 200).WeaponGainAt);
        var repeated = Read(40, 200);
        Assert.Equal(30L, repeated.WeaponGainAt);
        Assert.Equal(40L, repeated.FullBondAt);
    }

    [Fact]
    public void FullAfterGapRequiresRecentUnfilledBondFromSameAvatar()
    {
        var tracker = new ServantObservation();
        ServantFrame Read(long time, double? value) =>
            tracker.Observe(time, value, false, SkillCdState.Ready, BurstReadyState.Unknown);
        Read(0, 195);
        Read(300, null);
        Assert.Equal(1000L, Read(1000, 200).WeaponGainAt);
        Assert.Equal(1000L, Read(1400, 200).WeaponGainAt);
        Read(1500, 195);
        tracker.Reset();
        Assert.Null(Read(1600, 200).WeaponGainAt);
        Read(1700, 195);
        Read(1800, 195);
        Assert.Null(Read(2801, 200).WeaponGainAt);
    }

    [Fact]
    public void ShortGapDoesNotTurnARebaseIntoANormalHitOrCarryItAcrossSwitches()
    {
        var observation = new ServantObservation();
        ServantFrame Read(long t, double? value) => observation.Observe(t, value, false,
            SkillCdState.Ready, BurstReadyState.Unknown);
        Read(0, 10);
        Assert.Null(Read(260, null).Bond);
        var after = Read(400, 35);
        Assert.Equal(400L, after.WeaponGainAt);
        Assert.Equal(0, after.Increases);
        Assert.Null(after.LastChange);
        Read(700, null);
        observation.Reset();
        Assert.Null(Read(750, 60).WeaponGainAt);
        Assert.Null(Read(1800, 85).WeaponGainAt);
    }

    [Fact]
    public void SnapshotKeepsTheStartingValueAndBothCountsAcrossActions()
    {
        var run = new Run("a(0.2)");
        run.Start();
        run.Advance(190);
        run.Advance(10, 76);
        Assert.Equal(Phase.Normal, run.Combat.Current);
        Assert.Equal(new[] { (Button.A, Stroke.Down), (Button.A, Stroke.Up), (Button.A, Stroke.Down) }, run.Keys);
        Assert.True(run.Tracker.Confirming);
        run.Advance(10, 76);
        var down = run.Read(76);
        Assert.Equal(1, down.Decreases);
        Assert.Equal(80d, down.PreviousBond);
        Assert.Equal(run.Now, down.LastChange);
        run.Advance(10, 101);
        var up = run.Read(101);
        Assert.Equal(1, up.Increases);
        Assert.Equal(1, up.Decreases);
        Assert.Equal(76d, up.PreviousBond);
        Assert.Equal(80d, down.PreviousBond);
    }

    private static readonly Scalar Pink = new(138, 140, 255);

    [Theory]
    [InlineData(19.99, false)]
    [InlineData(20, true)]
    [InlineData(25, true)]
    [InlineData(30, true)]
    [InlineData(30.01, false)]
    [InlineData(150, false)]
    [InlineData(150.01, true)]
    public void WeaponGainUsesConfirmedPercentagePointsAndKeepsTheFirstHit(double gain, bool matches)
    {
        var observer = new ServantObservation();
        ServantFrame Read(long t, double bond) =>
            observer.Observe(t, bond, false, SkillCdState.Unknown, BurstReadyState.Unknown);
        Read(0, 0);
        Read(20, gain);
        Read(40, gain);
        Read(60, gain - 5);
        var end = Read(80, gain - 5);
        Assert.Equal(1, end.Increases);
        Assert.Equal(1, end.Decreases);
        Assert.Equal(matches ? 20L : (long?)null, end.WeaponGainAt);
        observer.Reset();
        Assert.Null(Read(100, gain).WeaponGainAt);
    }

    private static readonly Scalar Shifted = new(109, 106, 231);
    private static Mat Screen()
    {
        var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        image.Set(1010, 814, new Vec3b(34, 215, 150));
        return image;
    }

    private static void Bars(Mat image, int top, int bottom, Scalar color, int right = 1110)
    {
        Cv2.Rectangle(image, new Rect(right - top, 999, top, 4), color, -1);
        Cv2.Rectangle(image, new Rect(right - bottom, 1016, bottom, 4), color, -1);
    }

    private static void Icon(Mat image, Scalar color)
    {
        Cv2.Circle(image, new Point(1092, 967), 16, new Scalar(71, 75, 236), 2);
        Cv2.Rectangle(image, new Rect(1089, 957, 6, 20), color, -1);
        Cv2.Rectangle(image, new Rect(1082, 964, 20, 6), color, -1);
    }

    // 1080p 右端每行约 4px，尖端向上下两侧每行回退 1px。用左侧截断模拟增契。
    private static void RightTip(Mat image, Scalar color, int columns, int center = 1010)
    {
        for (int distance = 1 - columns; distance < columns; distance++)
        {
            int end = 1118 - Math.Abs(distance);
            int start = Math.Max(1118 - columns, end - 4);
            Cv2.Rectangle(image, new Rect(start, center + distance, end - start, 1), color, -1);
        }
    }

    [Theory]
    [InlineData(false, 1009)]
    [InlineData(false, 1010)]
    [InlineData(true, 1009)]
    [InlineData(true, 1010)]
    public void HalfTipRemainsLowBondAndCanTriggerBurstOrEnterSkillProbe(bool icon, int center)
    {
        using var image = Screen();
        var color = icon ? Shifted : Pink;
        if (icon) Icon(image, color);
        RightTip(image, color, 4, center);
        var bond = ServantBondDetector.Read(image, false);
        Assert.Equal(3.125, bond);
        var run = new Run("a(0.2)");
        run.Read(25);
        run.Now = 50;
        run.Read(bond);
        run.Now = 100;
        Assert.Equal(1, run.Read(bond).Decreases);
        run.Now = 300;
        var frame = run.Tracker.Observe(run.Now, bond, false, SkillCdState.Cooldown, BurstReadyState.Ready, 10);
        Assert.True(frame.IsLowBond);
        run.Combat.Returned();
        run.Combat.Tick(run.Now, frame);
        Assert.Contains((Button.Burst, Stroke.Press), run.Keys);

        var ready = new Run("a(0.2)") { Skill = SkillCdState.Ready };
        ready.Combat.Returned();
        ready.Combat.Tick(0, ready.Read(bond));
        Assert.Equal(Phase.Probe, ready.Combat.Current);
    }

    [Fact]
    public void TipAndShortBarsGrowContinuouslyIntoNormalMeasurement()
    {
        using var image = Screen();
        using var buffers = new ServantBondDetector.Buffers();
        Assert.Equal(0d, ServantBondDetector.Read(image, false, buffers));
        Icon(image, Pink);
        for (int columns = 3; columns <= 8; columns++)
        {
            RightTip(image, Pink, columns);
            Assert.Equal(6.25 * columns / 8, ServantBondDetector.Read(image, false, buffers));
        }
        for (int width = 1; width <= 6; width++)
        {
            Bars(image, width, width, Pink);
            Assert.Equal((width + 10) * 0.625, ServantBondDetector.Read(image, false, buffers));
        }
        Bars(image, 37, 37, Pink);
        Assert.True(ServantBondDetector.IsLow(ServantBondDetector.Read(image, false, buffers)));
        Bars(image, 38, 38, Pink);
        Assert.False(ServantBondDetector.IsLow(ServantBondDetector.Read(image, false, buffers)));
    }

    [Fact]
    public void RoundedTipAndAnExtraRowAtTheCornerStillGiveTheWholeTip()
    {
        using var image = Screen();
        Icon(image, Pink);
        // 木桩场景中尖端最右一列受混色影响，顶点三行等宽，交界处上边比下边多一行。
        int[] edges = [0, 0, 1, 2, 3, 4, 5, 6, 7, 7, 7, 6, 5, 4, 3, 2, 1, 0];
        for (int y = 0; y < edges.Length; y++)
        {
            int width = Math.Min(4, edges[y] + 1);
            Cv2.Rectangle(image, new Rect(1111 + edges[y] - width, 1000 + y, width, 1), Pink, -1);
        }
        Assert.Equal(6.25, ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void TipWithoutIconNeedsVisibleHealthAndDefaultColor()
    {
        using var image = Screen();
        RightTip(image, Shifted, 4);
        Assert.Equal(0d, ServantBondDetector.Read(image, false));
        RightTip(image, Pink, 4);
        image.Set(1010, 814, new Vec3b(0, 0, 0));
        Assert.Null(ServantBondDetector.Read(image, false));
        Assert.Equal(3.125, ServantBondDetector.Read(image, true));
    }

    [Fact]
    public void SolidGlowBesideARealTipCannotImitateShortBars()
    {
        using var image = Screen();
        RightTip(image, Pink, 8);
        Cv2.Rectangle(image, new Rect(1105, 999, 5, 21), Pink, -1);
        Assert.Null(ServantBondDetector.Read(image, false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneSidedTipOrFlameOnlyFallsBackWithAnIcon(bool icon)
    {
        using var image = Screen();
        if (icon) Icon(image, Pink);
        double? expected = icon ? 1d : null;
        RightTip(image, Pink, 8);
        Cv2.Rectangle(image, new Rect(1110, 1011, 10, 10), Scalar.All(0), -1);
        Assert.Equal(expected, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1110, 998, 10, 23), Scalar.All(0), -1);
        Cv2.Rectangle(image, new Rect(1114, 1007, 4, 7), Pink, -1);
        Assert.Equal(expected, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1110, 998, 10, 23), Pink, -1);
        Assert.Equal(expected, ServantBondDetector.Read(image, false));
    }

    [Theory]
    [InlineData(5, 1)]
    [InlineData(60, 1)]
    public void VisibleTipCannotOverrideMismatchedBars(int top, int bottom)
    {
        using var image = Screen();
        RightTip(image, Pink, 8);
        Bars(image, top, bottom, Pink);
        Assert.Null(ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void WeaponFromEmptyGivesThreeSeparateGainsOf25()
    {
        var run = new Run("attack(2)");
        using var image = Screen();
        Assert.Equal(0, run.Read(ServantBondDetector.Read(image, false)).Bond);
        Icon(image, Pink);
        int[] widths = [30, 70, 110];
        for (int i = 0; i < widths.Length; i++)
        {
            Bars(image, widths[i], widths[i], Pink);
            run.Now += 100;
            var frame = run.Read(ServantBondDetector.Read(image, false));
            Assert.Equal(25d * (i + 1), frame.Bond);
            Assert.Equal(i + 1, frame.Increases);
            Assert.Equal(run.Now, frame.WeaponGainAt);
        }
    }

    private static void FullBar(Mat image, int slopeColumns)
    {
        Bars(image, 300, 300, Pink);
        for (int i = 1; i <= slopeColumns; i++)
        {
            Cv2.Rectangle(image, new Rect(810 - i, 1002 + i, 1, 4), Pink, -1);
            Cv2.Rectangle(image, new Rect(810 - i, 1015 - i, 1, 4), Pink, -1);
        }
    }

    [Theory]
    [InlineData(0, 193.75)]
    [InlineData(2, 195)]
    [InlineData(7, 200)]
    public void FullRequiresBothSlopingEdgesToReachTheTip(int columns, double expected)
    {
        using var image = Screen();
        FullBar(image, columns);
        Assert.Equal(expected, ServantBondDetector.Read(image, false));
        Icon(image, Pink);
        var bond = ServantBondDetector.Read(image, false);
        Assert.Equal(expected, bond);
        Assert.Equal(expected == 200, new Run("attack(2)").Read(bond).FullBondSince(0));
    }

    [Fact]
    public void APartiallyObscuredTipCannotTurnOneCompleteEdgeIntoFullBond()
    {
        using var image = Screen();
        Icon(image, Pink);
        FullBar(image, 7);
        Cv2.Rectangle(image, new Rect(803, 1011, 7, 9), Scalar.All(0), -1);
        Assert.Equal(1d, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1070, 945, 44, 44), Scalar.All(0), -1);
        Assert.Null(ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void SixHitsFromFullResetTheNormalAttackTimerOnEveryDecrease()
    {
        using var image = Screen();
        Icon(image, Pink);
        FullBar(image, 7);
        var full = ServantBondDetector.Read(image, false);
        Assert.Equal(200d, full);
        var run = new Run("attack(2)");
        Assert.Equal(Checkpoint.OpeningComplete, run.Advance(110, full));
        Assert.Equal(Checkpoint.None, run.Advance(500, full));
        long lastFull = run.Now;
        // 各次命中的上下红条长度取自 1080p 连续截图，每次消耗当前契量的 7.5%。
        int[] widths = [286, 264, 243, 224, 207, 190];
        for (int i = 0; i < widths.Length; i++)
        {
            Cv2.Rectangle(image, new Rect(800, 998, 310, 23), Scalar.All(0), -1);
            Bars(image, widths[i], widths[i], Pink);
            var bond = ServantBondDetector.Read(image, false);
            Assert.InRange(Math.Abs(bond!.Value - 200 * Math.Pow(0.925, i + 1)), 0, 0.5);
            Assert.Equal(Checkpoint.None, run.Advance(500, bond));
            var frame = run.Read(bond);
            Assert.Equal(i + 1, frame.Decreases);
            Assert.Equal(lastFull, frame.FullBondAt);
            Assert.Null(frame.QuietThrough);
        }
    }

    [Theory]
    [InlineData(35, 35, true)]
    [InlineData(36, 38, true)]
    [InlineData(37, 37, true)]
    [InlineData(38, 37, false)]
    [InlineData(39, 39, false)]
    public void LowBondUsesMeanWidthForBothCooldownReadingAndBurst(int top, int bottom, bool low)
    {
        using var image = Screen();
        Icon(image, Pink);
        Bars(image, top, bottom, Pink);
        var bond = ServantBondDetector.Read(image, false);
        Assert.Equal(((top + bottom) / 2d + 10) * 0.625, bond!.Value, 5);

        var sampler = new ServantStatusSampler<int>(null, _ => SkillCdState.Cooldown,
            _ => BurstReadyState.Ready, _ => 10);
        sampler.Sample(0, 0, bond, true, false);
        Assert.Equal(low, sampler.Seconds.HasValue);
        var run = new Run("a(0.2)");
        var frame = run.Tracker.Observe(0, bond, false, sampler.Skill, sampler.Burst, sampler.Seconds);
        Assert.Equal(low, run.Combat.LowBondBurst(frame));
    }

    [Theory]
    [InlineData(38, 37, true)]
    [InlineData(37, 38, false)]
    public void OnePixelCrossingChangesOnlyLowBondClassification(int start, int end, bool low)
    {
        var run = new Run("a(0.2)");
        run.Read((start + 10) * 0.625);
        run.Now += 30;
        var frame = run.Read((end + 10) * 0.625);
        Assert.Equal(low, frame.IsLowBond);
        Assert.Equal(0, frame.Increases);
        Assert.Equal(0, frame.Decreases);
        Assert.Null(frame.LastChange);
        Assert.Null(frame.WeaponGainAt);
        run.Now += 30;
        Assert.Equal(low, run.Read(null).IsLowBond);
        run.Now += 220;
        Assert.False(run.Read(null).IsLowBond);
    }

    [Fact]
    public void UnknownOrUnconfirmedDropDoesNotTriggerLowBond()
    {
        var run = new Run("a(0.2)");
        Assert.False(run.Read(null).IsLowBond);
        run.Read(80);
        run.Now += 30;
        Assert.False(run.Read(0).IsLowBond);
        run.Now += 30;
        Assert.True(run.Read(0).IsLowBond);
    }

    [Fact]
    public void UsesInnerEmblemColorOnlyOnFramesWithIcon()
    {
        using var image = Screen();
        Bars(image, 110, 110, Shifted);
        Icon(image, Shifted);
        Assert.Equal(75d, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1070, 945, 44, 44), Scalar.All(0), -1);
        Assert.Equal(0d, ServantBondDetector.Read(image, false));
        Bars(image, 110, 110, Pink);
        Assert.Equal(75d, ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void FourChannelCaptureWithRowPaddingKeepsTheSameBond()
    {
        using var screen = Screen();
        Icon(screen, Shifted);
        Bars(screen, 111, 110, Shifted);
        using var padded = new Mat(1080, 1936, MatType.CV_8UC4, Scalar.All(0));
        using var capture = new Mat(padded, new Rect(8, 0, 1920, 1080));
        Cv2.CvtColor(screen, capture, ColorConversionCodes.BGR2BGRA);
        Assert.False(capture.IsContinuous());
        var expected = ServantBondDetector.Read(screen, false);
        Assert.True(expected > 0);
        Assert.Equal(expected, ServantBondDetector.Read(capture, false));
    }

    [Fact]
    public void DifferentEmblemTintStillRequiresTwoMatchingBars()
    {
        using var image = Screen();
        Icon(image, Shifted);
        Bars(image, 110, 110, Pink);
        Assert.Equal(75d, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1000, 1016, 110, 4), Scalar.All(0), -1);
        Assert.Equal(1d, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1070, 945, 44, 44), Scalar.All(0), -1);
        Assert.Null(ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void DimRingAndUnevenLineThicknessStillGiveTheFullWidth()
    {
        using var image = Screen();
        // 录屏中的图标比细线偏紫，外圈偏暗，上下线的有效厚度有差别。
        Icon(image, new Scalar(143, 127, 233));
        Cv2.Circle(image, new Point(1092, 967), 16, new Scalar(128, 91, 145), 2);
        Cv2.Rectangle(image, new Rect(1000, 1000, 110, 2), new Scalar(129, 118, 246), -1);
        Cv2.Rectangle(image, new Rect(1000, 1016, 110, 3), new Scalar(138, 113, 238), -1);
        Cv2.Rectangle(image, new Rect(1030, 1000, 2, 2), Scalar.All(0), -1);
        Cv2.Rectangle(image, new Rect(1060, 1018, 30, 1), Scalar.All(0), -1);
        Assert.Equal(75d, ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void OneObscuredLineCannotReportALossEvenWhenBothTailsMatchTheFixedColor()
    {
        using var image = Screen();
        Icon(image, Pink);
        Bars(image, 110, 110, Pink);
        var tracker = new ServantObservation();
        ServantFrame Observe(long now) => tracker.Observe(now, ServantBondDetector.Read(image, false),
            false, SkillCdState.Ready, BurstReadyState.Ready);
        Assert.Equal(75d, Observe(0).Bond);

        // 上线左段变暗，下线左段被遮挡。截取固定颜色时两条看起来都只剩 70 像素。
        Cv2.Rectangle(image, new Rect(1000, 999, 40, 4), Shifted, -1);
        Cv2.Rectangle(image, new Rect(1000, 1016, 40, 4), Scalar.All(0), -1);
        Assert.Equal(1d, ServantBondDetector.Read(image, false));
        var fallback = Observe(33);
        Assert.Equal(1d, fallback.Bond);
        Assert.True(fallback.IsLowBond);
        Assert.Equal(0, Observe(66).Decreases);

        Cv2.Rectangle(image, new Rect(1000, 999, 40, 4), Scalar.All(0), -1);
        Observe(99);
        Assert.Equal(1, Observe(132).Decreases);
    }

    [Fact]
    public void BlendedEdgeDoesNotJumpWhenItCrossesTheColorThreshold()
    {
        using var image = Screen();
        Icon(image, Pink);
        Bars(image, 110, 110, Pink);
        double ReadEdge(int red)
        {
            var color = new Scalar(138, 140, red);
            Cv2.Rectangle(image, new Rect(998, 999, 2, 4), color, -1);
            Cv2.Rectangle(image, new Rect(998, 1016, 2, 4), color, -1);
            return ServantBondDetector.Read(image, false)!.Value;
        }
        Assert.InRange(Math.Abs(ReadEdge(216) - ReadEdge(217)), 0, 0.1);
    }

    [Fact]
    public void RingOrPinkPatchAloneCannotRecalibrate()
    {
        using var image = Screen();
        Bars(image, 220, 220, Pink);
        Cv2.Circle(image, new Point(1092, 967), 16, new Scalar(71, 75, 236), 2);
        Assert.Equal(143.75, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1070, 945, 44, 44), Scalar.All(0), -1);
        Cv2.Circle(image, new Point(1092, 967), 8, Shifted, -1);
        Assert.Equal(143.75, ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void SymbolWithMissingBarsImmediatelyEntersLowBondFlow()
    {
        using var image = Screen();
        Icon(image, Pink);
        var run = new Run("a(0.2)") { Skill = SkillCdState.Ready };
        var frame = run.Read(ServantBondDetector.Read(image, false));
        Assert.Equal(1d, frame.Bond);
        Assert.Equal(Checkpoint.None, run.Combat.Tick(0, frame));
        Assert.Equal(Phase.Probe, run.Combat.Current);
    }

    [Fact]
    public void EmblemTintWithoutRingDistinguishesOnePercentFromEmpty()
    {
        const int x = 1092;
        using var image = Screen();
        using var buffers = new ServantBondDetector.Buffers();
        var run = new Run("a(0.2)");
        ServantFrame Sample() => run.Read(ServantBondDetector.Read(image, false, buffers));
        Assert.Equal(0d, Sample().Bond);
        Cv2.Rectangle(image, new Rect(x - 3, 957, 6, 20), Shifted, -1);
        Cv2.Rectangle(image, new Rect(x - 10, 964, 20, 6), Shifted, -1);
        run.Now = 30;
        var present = Sample();
        Assert.Equal(1d, present.Bond);
        Assert.Equal(0, present.Increases);
        Cv2.Rectangle(image, new Rect(x - 12, 955, 24, 24), Scalar.All(0), -1);
        run.Now = 60;
        var empty = Sample();
        Assert.Equal(0d, empty.Bond);
        Assert.Equal(0, empty.Decreases);
    }

    [Fact]
    public void RingIsolatedSpotAndSolidGlowDoNotGiveOnePercent()
    {
        using var image = Screen();
        Cv2.Rectangle(image, new Rect(825, 957, 6, 20), Pink, -1);
        Cv2.Rectangle(image, new Rect(818, 964, 20, 6), Pink, -1);
        Assert.Equal(0d, ServantBondDetector.Read(image, false));
        Cv2.Circle(image, new Point(1092, 967), 16, new Scalar(71, 75, 236), 2);
        Assert.Equal(0d, ServantBondDetector.Read(image, false));
        Cv2.Circle(image, new Point(1099, 967), 2, Pink, -1);
        Assert.Equal(0d, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1070, 945, 44, 44), Pink, -1);
        Assert.Equal(0d, ServantBondDetector.Read(image, false));
    }

    [Theory]
    [InlineData(25)]
    [InlineData(200)]
    public void BriefIconOnlyFramesDoNotTriggerWeaponWhenTheBarReturns(double bond)
    {
        var run = new Run("a(0.2)");
        run.Read(bond);
        run.Now = 30;
        Assert.Equal(1d, run.Read(1).Bond);
        run.Now = 60;
        Assert.Equal(1d, run.Read(1).Bond);
        run.Now = 90;
        var recovered = run.Read(bond);
        Assert.Equal(bond, recovered.Bond);
        Assert.Equal(0, recovered.Decreases);
        Assert.Equal(0, recovered.Increases);
        Assert.Null(recovered.WeaponGainAt);
    }

    [Theory]
    [InlineData(110, 107, 1110)]
    [InlineData(110, 70, 1110)]
    [InlineData(110, 110, 1060)]
    [InlineData(60, 120, 1110)]
    public void AsymmetricOrDetachedBarsAreUnreadable(int top, int bottom, int right)
    {
        using var image = Screen();
        Bars(image, top, bottom, Pink, right);
        Assert.Null(ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void AFlameAcrossTheHealthBarCannotLookLikeTwoEdges()
    {
        using var image = Screen();
        Cv2.Rectangle(image, new Rect(1000, 998, 110, 23), Pink, -1);
        Assert.Null(ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void BroadGlowBeyondBothEdgesIsNotABond()
    {
        using var image = Screen();
        Icon(image, Pink);
        Cv2.Rectangle(image, new Rect(1000, 998, 110, 6), Pink, -1);
        Cv2.Rectangle(image, new Rect(1000, 1015, 110, 6), Pink, -1);
        Assert.Equal(1d, ServantBondDetector.Read(image, false));
        Cv2.Rectangle(image, new Rect(1070, 945, 44, 44), Scalar.All(0), -1);
        Assert.Null(ServantBondDetector.Read(image, false));
    }

    [Fact]
    public void IgnoresSeparatedFlameAndUsesBothSubpixelEdgeLengths()
    {
        using var image = Screen();
        Bars(image, 110, 111, Pink);
        Cv2.Rectangle(image, new Rect(845, 998, 60, 23), Pink, -1);
        image.Set(999, 1000, new Vec3b(0, 0, 0));
        Assert.Equal(75.234375, ServantBondDetector.Read(image, false)!.Value, 5);
    }
}
