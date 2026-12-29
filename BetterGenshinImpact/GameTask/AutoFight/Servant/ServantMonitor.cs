using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal sealed class ServantMonitor
{
    // 仅在第一次实际索敌时创建，和寻路的小地图处理器各自独立。
    private sealed class Resources : IDisposable
    {
        public readonly ServantBondDetector.Buffers Buffers = new();
        private MiniMapPreprocessor? _map;
        public MiniMapPreprocessor Map => _map ??= new();

        public void Dispose()
        {
            _map?.Dispose();
            Buffers.Dispose();
        }
    }

    private static readonly ServantDetectionPool<Resources> Pool = new(() => new Resources());
    private readonly ServantObservation _observation = new();
    private readonly ServantStatusSampler<ImageRegion> _status;
    private readonly bool _checkActiveAvatar;
    private int _reset;
    private volatile ServantFrame? _latest;
    public ServantFrame? Latest => _latest;
    public volatile bool Fast, ReadFacing, ReadCooldown;

    public ServantMonitor(Avatar avatar, bool checkActiveAvatar)
    {
        _checkActiveAvatar = checkActiveAvatar;
        var context = new AvatarActiveCheckContext();
        bool IsActive(ImageRegion region)
        {
            var rects = avatar.CombatScenes.GetAvatars().Select(a => a.IndexRect).ToArray();
            return PartyAvatarSideIndexHelper.GetAvatarIndexIsActiveWithContext(region, rects, context) == avatar.Index;
        }

        _status = new(checkActiveAvatar ? IsActive : null, region => avatar.IsESkillReadyByClassify(region).State,
            Avatar.IsBurstReadyByClassify, avatar.ReadSkillCdSecondsByOcr);
    }

    public void Invalidate() => Interlocked.Exchange(ref _reset, 1);

    private void Reset(ServantStatusFeed<ImageRegion> feed)
    {
        ClearObservation();
        feed.Reset();
    }

    private void ClearObservation()
    {
        _observation.Reset();
        _latest = null;
    }

    public Task StartAsync(bool reuse, CancellationToken token) =>
        Pool.RunAsync(reuse, (resources, worker) => Run(resources, worker, token));

    private void Run(Resources resources, ServantWorker worker, CancellationToken token)
    {
        long nextWarning = 0;
        void Warn(Exception ex)
        {
            long now = Environment.TickCount64;
            long next = Interlocked.Read(ref nextWarning);
            if (now >= next && Interlocked.CompareExchange(ref nextWarning, now + 5000, next) == next)
                Logger.LogWarning(ex, "仆人状态采样异常，等待新画面");
        }

        var feed = new ServantStatusFeed<ImageRegion>(_status, _checkActiveAvatar, worker, Environment.TickCount64, Warn);
        try
        {
            while (!token.IsCancellationRequested && !AutoFightTask.FightEndTotoly)
            {
                long start = Environment.TickCount64;
                try
                {
                    bool returning = AutoFightTask.IsReturningToFightPoint;
                    if (Interlocked.Exchange(ref _reset, 0) != 0 || returning) Reset(feed);
                    if (!returning) Sample(start, resources, feed);
                }
                catch (Exception ex)
                {
                    Warn(ex);
                }
                int period = _observation.Confirming ? 10 : Fast ? 16 : 30;
                token.WaitHandle.WaitOne((int)Math.Max(1, period - (Environment.TickCount64 - start)));
            }
        }
        finally
        {
            // 确保最后一张截图已用完且释放，之后才可把这对线程交给下一场。
            feed.Drain();
        }
    }

    private void Sample(long now, Resources resources, ServantStatusFeed<ImageRegion> feed)
    {
        if (feed.WaitingForAvatar(now))
        {
            // 切人结果可能在上一帧发布后才返回。停采期间不能沿用原角色的最后一帧。
            ClearObservation();
            return;
        }
        var captured = TaskContext.Instance().Runtime?.Capture.Capture();
        if (captured == null) return;
        if (!_observation.NewFrame(captured.FrameIdentity))
        {
            captured.Dispose();
            return;
        }
        ImageRegion region;
        try { region = new CaptureContent(captured.Frame, 0, 0).CaptureRectArea; }
        catch { captured.Dispose(); throw; }
        bool handedOff = false;
        try
        {
            if (!CombatHealthDetector.IsPaimonVisible(region) && !Bv.IsInMainUi(region))
            {
                Reset(feed);
                _latest = new(now, null, 0, 0, false, SkillCdState.Unknown, BurstReadyState.Unknown, HudHidden: true);
                return;
            }
            bool red = CombatHealthDetector.IsRedBlood(region);
            var bond = ServantBondDetector.Read(region.SrcMat, red, resources.Buffers);
            Facing? facing = null;
            if (ReadFacing && feed.Latest.Active == true)
            {
                using var mini = new Mat(region.SrcMat, MapAssets.Get(region).MimiMapRect);
                var arrow = CharacterOrientation.Compute(mini);
                var (camera, confidence) = resources.Map.PredictRotationWithConfidence(mini);
                if (arrow != -1 && confidence >= 0.2 && float.IsFinite(camera))
                    facing = new(arrow, camera);
            }

            // 交接后不再访问 region，避免复制整帧或跨线程同时使用同一个 Mat。
            handedOff = feed.TrySubmit(now, region, bond, ReadCooldown, Fast);
            var status = feed.StatusAt(now);
            if (status.Active != true)
            {
                ClearObservation();
                return;
            }
            _latest = _observation.Observe(now, bond, red, status.Skill, status.Burst,
                status.Seconds, facing, status.SampledAt);
        }
        finally
        {
            if (!handedOff) region.Dispose();
        }
    }
}
