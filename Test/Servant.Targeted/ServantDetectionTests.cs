using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using OpenCvSharp;
using Xunit;

namespace ServantTargeted;

public class ServantDetectionTests
{
    private sealed class Item(int value = 0) : IDisposable
    {
        public int Value => value;
        public int Released { get; private set; }
        public void Dispose() => Released++;
    }

    private sealed class Clock : TimeProvider
    {
        public long Minutes;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => TimeSpan.FromMinutes(Minutes).Ticks;
        public Action? Fire;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromMinutes(10), dueTime);
            Assert.Equal(Timeout.InfiniteTimeSpan, period);
            Fire = () => callback(state); // 可以模拟旧计时器已到期、回调仍在排队。
            return new TestTimer();
        }

        private sealed class TestTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ReusesBothThreadsResetsDeadlineAndDoesNotRetainFightContext()
    {
        var clock = new Clock();
        var pool = new ServantDetectionPool<Item>(() => new(), clock);
        var context = new AsyncLocal<int>();
        var runs = new List<(Item Resources, int Bond, int Skills, int Context)>();
        void Detect(Item item, ServantWorker skills)
        {
            int bond = Environment.CurrentManagedThreadId;
            skills.Run(() => runs.Add((item, bond, Environment.CurrentManagedThreadId, context.Value)))
                .GetAwaiter().GetResult();
        }

        context.Value = 1;
        await pool.RunAsync(true, Detect);
        var first = runs.Single();
        Assert.NotEqual(first.Bond, first.Skills);
        var oldTimer = clock.Fire!;
        clock.Minutes = 9;
        context.Value = 2;
        await pool.RunAsync(true, Detect);
        Assert.Equal((first.Resources, first.Bond, first.Skills, 2), runs[1]);
        clock.Minutes = 10;
        oldTimer();
        Assert.Equal(0, first.Resources.Released);
        clock.Minutes = 19;
        clock.Fire!();
        Assert.Equal(1, first.Resources.Released);
        Assert.Equal(2, runs.Count);

        await pool.RunAsync(false, Detect);
        Assert.NotSame(first.Resources, runs[2].Resources);
        Assert.Equal(1, runs[2].Resources.Released);
    }

    [Fact]
    public async Task ExpiredOrOptedOutWorkerIsNotReusedEvenIfTimerIsLate()
    {
        var clock = new Clock();
        var pool = new ServantDetectionPool<Item>(() => new(), clock);
        List<Item> used = [];
        void Record(Item resource, ServantWorker _) => used.Add(resource);
        await pool.RunAsync(true, Record);
        clock.Minutes = 10;
        await pool.RunAsync(true, Record);
        await pool.RunAsync(false, Record);
        await pool.RunAsync(false, Record);
        Assert.Equal(4, used.Distinct().Count());
        Assert.All(used, item => Assert.Equal(1, item.Released));
    }

    [Fact]
    public async Task FailureReleasesResourcesAndNextSessionStartsClean()
    {
        var pool = new ServantDetectionPool<Item>(() => new());
        Item? old = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => pool.RunAsync(true, (item, _) =>
        {
            old = item;
            throw new InvalidOperationException();
        }));
        Assert.Equal(1, old!.Released);
        await pool.RunAsync(false, (item, _) => Assert.NotSame(old, item));
    }

    [Fact]
    public void EveryFightUsesCurrentBondFramesAndDelaysOnlyCooldownOcr()
    {
        using var worker = new ServantWorker("status-test");
        List<int> avatar = [], skill = [], burst = [], ocr = [];
        for (int fight = 0; fight < 2; fight++)
        {
            int start = 2000 * fight;
            var sampler = new ServantStatusSampler<Item>(
                frame => { avatar.Add(frame.Value); return true; },
                frame => { skill.Add(frame.Value); return SkillCdState.Cooldown; },
                frame => { burst.Add(frame.Value); return BurstReadyState.Ready; },
                frame => { ocr.Add(frame.Value); return 12; });
            var feed = new ServantStatusFeed<Item>(sampler, true, worker, start, ex => Assert.Fail(ex.Message));
            Assert.Null(feed.Latest.Active);
            Assert.Null(feed.Latest.Seconds);
            for (int t = start; t < start + 1500; t += 25)
            {
                var frame = new Item(t);
                bool taken = feed.TrySubmit(t, frame, 20, true, true);
                Assert.Equal(t % 500 == 0, taken);
                if (!taken) frame.Dispose();
                feed.Drain();
                Assert.Equal(1, frame.Released);
                Assert.True(feed.Latest.Active);
                Assert.Equal(SkillCdState.Cooldown, feed.Latest.Skill);
                Assert.Equal(BurstReadyState.Ready, feed.Latest.Burst);
                Assert.Equal(t / 500 * 500, feed.Latest.SampledAt);
                Assert.Equal(t >= start + 1000 ? 12d : null, feed.Latest.Seconds);
            }
        }
        Assert.Equal(new[] { 0, 500, 1000, 2000, 2500, 3000 }, avatar);
        Assert.Equal(avatar, skill);
        Assert.Equal(avatar, burst);
        Assert.Equal(new[] { 1000, 3000 }, ocr);
    }

    [Fact]
    public void SlowInferenceDoesNotBlockBondOrQueueFramesAndCannotUndoReset()
    {
        using var worker = new ServantWorker("status-slow");
        using var reading = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var seen = new List<int>();
        var sampler = new ServantStatusSampler<Item>(_ => true, frame =>
        {
            seen.Add(frame.Value);
            reading.Set();
            if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            return SkillCdState.Ready;
        }, _ => BurstReadyState.Ready, _ => 0);
        var feed = new ServantStatusFeed<Item>(sampler, true, worker, 0, ex => Assert.Fail(ex.Message));
        var first = new Item();
        Assert.True(feed.TrySubmit(0, first, 80, false, false));
        try
        {
            Assert.True(reading.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(feed.Latest.Active);
            Assert.Equal(0, first.Released);
            var tracker = new ServantObservation();
            ServantFrame? latest = null;
            for (int t = 10; t <= 550; t += 30)
            {
                using var frame = new Item(t);
                Assert.False(feed.TrySubmit(t, frame, 74, false, false));
                latest = tracker.Observe(t, t < 100 ? 80 : 74, false, feed.Latest.Skill, feed.Latest.Burst);
            }
            Assert.Equal(1, latest!.Decreases);
            feed.Reset();
        }
        finally { resume.Set(); }
        feed.Drain();
        Assert.Equal(1, first.Released);
        Assert.Null(feed.Latest.Active);
        Assert.Equal(SkillCdState.Unknown, feed.Latest.Skill);
        Assert.True(feed.TrySubmit(600, new Item(600), 74, false, false));
        feed.Drain();
        Assert.Equal(new[] { 0, 600 }, seen);
        Assert.Equal(600, feed.Latest.SampledAt);
    }

    [Fact]
    public void SwitchingOrStalledClassificationCannotRefreshOldReadySkills()
    {
        using var worker = new ServantWorker("status-switch");
        var sampler = new ServantStatusSampler<Item>(frame => frame.Value != 500,
            _ => SkillCdState.Ready, _ => BurstReadyState.Ready, _ => 0);
        var feed = new ServantStatusFeed<Item>(sampler, true, worker, 0, ex => Assert.Fail(ex.Message));
        void Send(int time)
        {
            Assert.True(feed.TrySubmit(time, new Item(time), 15, true, false));
            feed.Drain();
        }

        Send(0);
        Assert.Equal(BurstReadyState.Ready, feed.Latest.Burst);
        Send(500);
        Assert.True(feed.WaitingForAvatar(999));
        Assert.False(feed.WaitingForAvatar(1000));
        Assert.False(feed.Latest.Active);
        Assert.Null(feed.Latest.SampledAt);
        Send(1000);
        Assert.Equal(SkillCdState.Ready, feed.StatusAt(1500).Skill);
        var expired = feed.StatusAt(2000);
        Assert.True(expired.Active);
        Assert.Equal(SkillCdState.Unknown, expired.Skill);
        Assert.Equal(BurstReadyState.Unknown, expired.Burst);
        Assert.Null(expired.SampledAt);
    }

    [Fact]
    public void FailedInferenceReleasesTheFrameAndNextPollRecovers()
    {
        using var worker = new ServantWorker("status-error");
        var failures = new List<Exception>();
        var sampler = new ServantStatusSampler<Item>(null,
            frame => frame.Value == 0 ? throw new InvalidOperationException() : SkillCdState.Ready,
            _ => BurstReadyState.Ready, _ => 0);
        var feed = new ServantStatusFeed<Item>(sampler, false, worker, 0, failures.Add);
        var frame = new Item();
        Assert.True(feed.TrySubmit(0, frame, 15, true, false));
        feed.Drain();
        Assert.Single(failures);
        Assert.Equal(1, frame.Released);
        Assert.True(feed.Latest.Active);
        Assert.Equal(BurstReadyState.Unknown, feed.Latest.Burst);
        Assert.True(feed.TrySubmit(500, new Item(500), 15, true, false));
        feed.Drain();
        Assert.Equal(SkillCdState.Ready, feed.Latest.Skill);
    }

    [Fact]
    public void ReusedMasksNeverCarryBondFromThePreviousFrame()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.All(0));
        using var buffers = new ServantBondDetector.Buffers();
        var pink = new Scalar(138, 140, 255);
        Cv2.Rectangle(image, new Rect(1000, 999, 110, 4), pink, -1);
        Cv2.Rectangle(image, new Rect(1000, 1016, 110, 4), pink, -1);
        Assert.Equal(100d, ServantBondDetector.Read(image, false, buffers));
        image.SetTo(Scalar.All(0));
        Assert.Equal(0d, ServantBondDetector.Read(image, true, buffers));
        Assert.Null(ServantBondDetector.Read(image, false, buffers));
    }
}
