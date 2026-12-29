using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

/// <summary>一个专用后台线程。没有任务时阻塞等待，不占用线程池，也不轮询游戏。</summary>
internal sealed class ServantWorker : IDisposable
{
    private readonly BlockingCollection<Task> _jobs = new(1);
    private readonly Thread _thread;

    public ServantWorker(string name)
    {
        _thread = new Thread(Consume) { Name = name, IsBackground = true };
        // 不让首场战斗的上下文常驻。每项任务捕获当时的执行上下文（包括本次路线的朝向算法）。
        _thread.UnsafeStart();
    }

    public Task Run(Action action)
    {
        var job = new Task(action, TaskCreationOptions.RunContinuationsAsynchronously | TaskCreationOptions.DenyChildAttach);
        _jobs.Add(job);
        return job;
    }

    private void Consume()
    {
        foreach (var job in _jobs.GetConsumingEnumerable())
            job.RunSynchronously(TaskScheduler.Default);
    }

    public void Dispose()
    {
        _jobs.CompleteAdding();
        _thread.Join();
        _jobs.Dispose();
    }
}

/// <summary>最多保留一组空闲线程和识别资源。角色、截图、技能与契量状态由每场独立的监测器持有。</summary>
internal sealed class ServantDetectionPool<T>(Func<T> create, TimeProvider? clock = null) where T : class, IDisposable
{
    private sealed class Workers : IDisposable
    {
        public readonly ServantWorker Bond = new("仆人契量检测");
        public readonly ServantWorker Skills = new("仆人技能检测");
        public T? Resources;

        public void Dispose()
        {
            Bond.Dispose();
            Skills.Dispose();
            Resources?.Dispose();
        }
    }

    private static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly object _gate = new();
    private Workers? _idle;
    private ITimer? _timer;
    private long _parkedAt;

    public async Task RunAsync(bool reuse, Action<T, ServantWorker> detect)
    {
        var workers = Take(reuse) ?? new Workers();
        bool parked = false;
        try
        {
            await workers.Bond.Run(() => detect(workers.Resources ??= create(), workers.Skills)).ConfigureAwait(false);
            if (reuse) parked = TryPark(workers);
        }
        finally
        {
            if (!parked) workers.Dispose();
        }
    }

    private Workers? Take(bool reuse)
    {
        Workers? workers;
        lock (_gate)
        {
            workers = _idle;
            _idle = null;
            _timer?.Dispose();
            _timer = null;
            // 即使线程池繁忙、到期回调尚未执行，也不复用超时的线程。
            if (reuse && _clock.GetElapsedTime(_parkedAt) < IdleLimit) return workers;
        }
        workers?.Dispose();
        return null;
    }

    private bool TryPark(Workers workers)
    {
        lock (_gate)
        {
            if (_idle != null) return false;
            // 不让定时器保留本场的执行上下文。每次归还单独计时，过期的回调不能释放新一场的资源。
            ITimer? timer = null;
            using (ExecutionContext.SuppressFlow())
                timer = _clock.CreateTimer(_ => Expire(timer!), null, IdleLimit, Timeout.InfiniteTimeSpan);
            _timer = timer;
            _parkedAt = _clock.GetTimestamp();
            _idle = workers;
            return true;
        }
    }

    private void Expire(ITimer timer)
    {
        Workers? expired;
        lock (_gate)
        {
            if (_timer != timer) return;
            timer.Dispose();
            _timer = null;
            expired = _idle;
            _idle = null;
        }
        expired?.Dispose();
    }
}
