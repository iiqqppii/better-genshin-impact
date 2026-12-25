using System;
using System.Linq;
using System.Threading;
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
    private readonly ServantObservation _observation = new();
    private readonly ServantStatusSampler<ImageRegion> _status;
    private int _reset;
    private volatile ServantFrame? _latest;
    public ServantFrame? Latest => _latest;
    public volatile bool Fast, ReadFacing, ReadCooldown;

    public ServantMonitor(Avatar avatar, bool checkActiveAvatar)
    {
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

    private void Reset()
    {
        _observation.Reset();
        _latest = null;
        _status.Reset();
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
        if (_status.WaitingForAvatar(now)) return;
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
            // 单个头冠像素受缩放和特效影响时，再用 BGI 的主界面模板确认。
            if (!CombatHealthDetector.IsPaimonVisible(region) && !Bv.IsInMainUi(region))
            {
                Reset();
                _latest = new(now, null, 0, 0, false, SkillCdState.Unknown, BurstReadyState.Unknown, HudHidden: true);
                return;
            }
            bool red = CombatHealthDetector.IsRedBlood(region);
            var bond = ServantBondDetector.Read(region.SrcMat, red);
            _status.Sample(now, region, bond, ReadCooldown, Fast);
            if (!_status.Active)
            {
                _observation.Reset();
                _latest = null;
                return;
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
            _latest = _observation.Observe(now, bond, red, _status.Skill, _status.Burst,
                _status.Seconds, facing, _status.SampledAt);
        }
    }
}
