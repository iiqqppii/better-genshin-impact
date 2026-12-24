using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoFight.Servant;

internal sealed class ServantMonitor(Avatar avatar)
{
    private readonly ServantObservation _observation = new();
    private readonly AvatarActiveCheckContext _context = new();
    private long _skillAt = -250, _burstAt = -250;
    private SkillCdState _skill = SkillCdState.Unknown;
    private BurstReadyState _burst = BurstReadyState.Unknown;
    private double? _seconds;
    private int _reset;
    private ServantFrame? _baseline;
    private volatile ServantFrame? _latest;
    public ServantFrame? Latest => _latest;
    public volatile bool Fast, ReadFacing, ReadCooldown;

    public void Invalidate() => Interlocked.Exchange(ref _reset, 1);
    public void TrackFrom(ServantFrame frame) => Interlocked.Exchange(ref _baseline, frame);

    private void Reset()
    {
        Interlocked.Exchange(ref _baseline, null);
        _observation.Reset();
        _latest = null;
        _skillAt = _burstAt = -250;
        _seconds = null;
    }

    public void Run(CancellationToken token)
    {
        using var map = new MiniMapPreprocessor();
        long nextWarning = 0;
        while (!token.IsCancellationRequested && !AutoFightTask.FightEndTotoly)
        {
            long start = Environment.TickCount64;
            try
            {
                if (Interlocked.Exchange(ref _reset, 0) != 0 || AutoFightTask.IsReturningToFightPoint) Reset();
                if (Interlocked.Exchange(ref _baseline, null) is { } baseline && baseline == _latest)
                    _observation.TrackFrom(baseline.Bond);
                if (!AutoFightTask.IsReturningToFightPoint) Sample(start, map);
            }
            catch (Exception ex)
            {
                if (start >= nextWarning)
                {
                    Logger.LogWarning(ex, "仆人状态采样异常，等待新画面");
                    nextWarning = start + 5000;
                }
            }
            int period = _observation.Confirming ? 10 : Fast ? 16 : 30;
            token.WaitHandle.WaitOne((int)Math.Max(1, period - (Environment.TickCount64 - start)));
        }
    }

    private void Sample(long now, MiniMapPreprocessor map)
    {
        // 直接读取最新帧，采样线程不执行截图恢复、切人或任何模拟操作。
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
        using (region)
        {
            if (!CombatHealthDetector.IsPaimonVisible(region))
            {
                Reset();
                _latest = new(now, null, 0, 0, false, SkillCdState.Unknown, BurstReadyState.Unknown, HudHidden: true);
                return;
            }
            var rects = avatar.CombatScenes.GetAvatars().Select(a => a.IndexRect).ToArray();
            if (PartyAvatarSideIndexHelper.GetAvatarIndexIsActiveWithContext(region, rects, _context) != avatar.Index)
            {
                Reset();
                return;
            }

            bool red = CombatHealthDetector.IsRedBlood(region);
            var bond = ServantBondDetector.Read(region.SrcMat, red);
            if (now - _burstAt >= 120)
            {
                _burst = Avatar.IsBurstReadyByClassify(region);
                _burstAt = now;
            }
            if (now - _skillAt >= 90)
            {
                _skill = avatar.IsESkillReadyByClassify(region).State;
                _seconds = null;
                _skillAt = now;
                // 仅契空 Q 和冷却重置确认需要秒数。OCR 失败绝不推断剩余 CD。
                if (_skill == SkillCdState.Cooldown && ReadCooldown &&
                    (bond is <= 30 && _burst == BurstReadyState.Ready || Fast))
                {
                    double cd = avatar.ReadSkillCdSecondsByOcr(region);
                    if (cd is > 0 and <= 30) _seconds = cd;
                }
            }

            Facing? facing = null;
            if (ReadFacing)
            {
                using var mini = new Mat(region.SrcMat, MapAssets.Get(region).MimiMapRect);
                var arrow = CharacterOrientation.Compute(mini);
                var (camera, confidence) = map.PredictRotationWithConfidence(mini);
                if (arrow != -1 && confidence >= 0.2 && float.IsFinite(camera))
                    facing = new(arrow, camera);
            }
            _latest = _observation.Observe(now, bond, red, _skill, _burst, _seconds, facing);
        }
    }
}
