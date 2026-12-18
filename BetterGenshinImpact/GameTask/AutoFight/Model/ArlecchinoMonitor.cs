using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.GameTask.AutoFight.Model;

/// <summary>仆人整场战斗共用的读屏任务。只有执行脚本的线程可以操作按键、检查战斗结束。</summary>
internal sealed class ArlecchinoMonitor : IArlecchinoCombat, IDisposable
{
    private readonly Avatar _avatar;
    private readonly Func<bool> _check;
    private readonly CancellationTokenSource _stop;
    private readonly AutoResetEvent _changed = new(false);
    private readonly object _gate = new();
    private readonly Task _sampling;
    private ArlecchinoBondTracker _tracker = new();
    private ArlecchinoAutoEqState _health = new();
    private ArlecchinoReading _current = new() { Skill = SkillCdState.Unknown };
    private volatile bool _offField;
    private bool _suspectOffField;
    private int _avatarGeneration;
    private long _frameAt;
    private long _lastOcr;
    private long _lastWarning = -2000;
    private volatile bool _fast;

    public ArlecchinoMonitor(Avatar avatar, Func<bool> check)
    {
        _avatar = avatar;
        _check = check;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(avatar.Ct);
        _sampling = Task.Run(Sample);
    }

    public long Now => Stopwatch.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMillisecond;
    // 切走只打断当前动作，后台采样仍由整场战斗的取消令牌控制。
    public bool Stopped => _stop.IsCancellationRequested || AutoFightTask.FightEndTotoly || _offField;
    public bool Fast { set => _fast = value; }

    // 与队伍识别一致。联机只控制一人时没有可切换的编号块，亮色特效不能结束 attack 段。
    private bool OffField(ImageRegion region) =>
        _avatar.IndexRect != default && _avatar.CombatScenes.AvatarCount > 1 && !_avatar.IsActive(region);

    public bool ConfirmActive(ImageRegion region)
    {
        // 刚切回时，脚本线程的切人确认可能早于下一次后台采样。
        if (!HudVisible(region) || OffField(region)) return false;
        _offField = false;
        return true;
    }

    public ArlecchinoReading Read()
    {
        lock (_gate)
        {
            var value = _current;
            var now = Now;
            if (_frameAt != 0 && now - _frameAt > 250)
                value = value with { Bond = null, Red = false, HudHidden = true };
            if (now - value.SkillAt > 350 || value.Bond == null)
                value = value with { Skill = SkillCdState.Unknown, Cooldown = null };
            if (now - value.BurstAt > 350 || value.Bond == null)
                value = value with { QReady = false, BurstAt = 0 };
            return value;
        }
    }

    public void Input(GIActions action, KeyType type)
    {
        if (type != KeyType.KeyUp)
        {
            NewRetry.Do(() =>
            {
                InputHub.ThrowIfOperationCancelled();
                TaskControl.TrySuspend(_avatar.Ct);
                if (!Stopped) WindowFocusRecoveryService.CheckAndActivateGameWindow();
            }, TimeSpan.FromSeconds(1), 100);
            if (Stopped) return;
        }
        InputHub.Foreground.SimulateAction(action, type);
    }

    public bool CheckFinished() => !Stopped && _check();

    public void WaitForUpdate(int milliseconds)
    {
        InputHub.ThrowIfOperationCancelled();
        _changed.WaitOne(Math.Min(30, milliseconds));
    }

    private void Sample()
    {
        Task skills = Task.CompletedTask;
        long? lastId = null;
        long lastSkill = -1000, lastBurst = -1000;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var started = Now;
                ImageRegion? region = null;
                try
                {
                    // 采样线程不触发前台窗口恢复，不重复处理同一张 WGC 画面。
                    var frame = TaskContext.Instance().Runtime?.Capture?.Capture();
                    if (frame != null)
                    {
                        if (frame.FrameIdentity.HasValue && lastId == frame.FrameIdentity)
                        {
                            frame.Dispose();
                        }
                        else
                        {
                            lastId = frame.FrameIdentity;
                            try { region = new CaptureContent(frame.Frame, 0, 0).CaptureRectArea; }
                            catch
                            {
                                frame.Dispose();
                                throw;
                            }
                            var visible = Observe(region, started, lastId);
                            if (visible && skills.IsCompleted &&
                                (started - lastSkill >= 90 || started - lastBurst >= 120))
                            {
                                var readSkill = started - lastSkill >= 90;
                                var readBurst = started - lastBurst >= 120;
                                if (readSkill) lastSkill = started;
                                if (readBurst) lastBurst = started;
                                // 同一截图移交给推理任务。慢推理期间不积压旧帧，也不阻塞契、红血采样。
                                var owned = region;
                                var generation = _avatarGeneration;
                                skills = Task.Run(() => Classify(owned, started, readSkill, readBurst, generation));
                                region = null;
                            }
                        }
                    }
                }
                catch (Exception ex) { Warn(ex); }
                finally { region?.Dispose(); }

                var period = _tracker.HasCandidate ? 10 : _fast ? 16 : 30;
                _stop.Token.WaitHandle.WaitOne((int)Math.Max(1, period - (Now - started)));
            }
        }
        finally { skills.GetAwaiter().GetResult(); }
    }

    internal static bool HudVisible(ImageRegion region)
    {
        if (CombatHealthDetector.IsPaimonVisible(region)) return true;
        using var paimon = region.Find(ElementAssets.Instance.PaimonMenuRo);
        return !paimon.IsEmpty();
    }

    private bool Observe(ImageRegion region, long at, long? id)
    {
        var visible = HudVisible(region);
        if (visible && OffField(region))
        {
            // 过滤一帧编号框闪白，避免重置契量计数、提前触发 TXT 末尾检查。
            if (!_suspectOffField)
            {
                _suspectOffField = true;
                return false;
            }
            if (!_offField)
            {
                lock (_gate)
                {
                    _offField = true;
                    _avatarGeneration++;
                    _tracker = new();
                    _health = new();
                    _current = new() { Skill = SkillCdState.Unknown };
                    _frameAt = 0;
                }
                _changed.Set();
            }
            return false;
        }
        _suspectOffField = false;
        if (_offField && !visible) return false;
        var bond = visible ? ArlecchinoBondDetector.MeasurePercent(region.SrcMat) : null;
        _tracker.Observe(bond, at, id);
        _health.Observe(visible && ArlecchinoBondDetector.IsRedBlood(region.SrcMat), bond > 0, DateTime.UtcNow);
        lock (_gate)
        {
            _frameAt = at;
            if (visible) _offField = false;
            _current = _current with
            {
                HudHidden = !visible,
                StableFrameAt = _tracker.Stable.HasValue && !_tracker.HasCandidate ? at : 0,
                Bond = _tracker.Stable, Increases = _tracker.Increases, Decreases = _tracker.Decreases,
                ChangedAt = _tracker.LastChangedAt, IncreasedAt = _tracker.LastIncreaseAt,
                Red = _health.IsRedBloodConfirmed
            };
        }
        _changed.Set();
        return visible;
    }

    private void Classify(ImageRegion region, long at, bool readSkill, bool readBurst, int generation)
    {
        using (region)
        {
            try
            {
                var previous = Read();
                var skill = readSkill ? _avatar.IsESkillReadyByClassify(region).State : previous.Skill;
                var burst = readBurst ? Avatar.IsBurstReadyByClassify(region) : BurstReadyState.Unknown;
                var ready = readBurst ? burst == BurstReadyState.Ready : previous.QReady;
                // 识别不清时不能用来确认上一次 Q 成功，不读取 Q 的秒数或充能量。
                var burstAt = !readBurst ? previous.BurstAt : burst == BurstReadyState.Unknown ? 0 : at;
                double? cd = previous.Cooldown;
                if (skill != SkillCdState.Cooldown || previous.Bond is not <= 30 || !ready)
                    cd = null;
                else if (at - _lastOcr >= 300)
                {
                    _lastOcr = at;
                    var seconds = _avatar.ReadSkillCdSecondsByOcr(region);
                    cd = seconds is > 0 && seconds <= _avatar.CombatAvatar.SkillCd ? seconds : null;
                }
                lock (_gate)
                {
                    // 切走前提交的慢推理可能在切回后才结束。
                    if (_avatarGeneration != generation) return;
                    _current = _current with
                    {
                        Skill = skill, SkillAt = readSkill ? at : previous.SkillAt, Cooldown = cd,
                        QReady = ready, BurstAt = burstAt
                    };
                }
                _changed.Set();
            }
            catch (Exception ex) { Warn(ex); }
        }
    }

    private void Warn(Exception ex)
    {
        var last = Interlocked.Read(ref _lastWarning);
        var now = Now;
        if (now - last < 2000 || Interlocked.CompareExchange(ref _lastWarning, now, last) != last) return;
        TaskControl.Logger.LogWarning(ex, "仆人特化读屏失败，等待下一帧");
    }

    public void Dispose()
    {
        _stop.Cancel();
        try { _sampling.GetAwaiter().GetResult(); }
        finally
        {
            _changed.Dispose();
            _stop.Dispose();
        }
    }
}
