using System;
using System.Text.Json.Serialization;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.AutoFight;

public partial class AutoFightConfig : IJsonOnDeserialized
{
    [ObservableProperty] private bool _servantEnabled;
    [ObservableProperty] private bool _servantLogEnabled = true;
    [ObservableProperty] private bool _servantReuseDetection;
    [ObservableProperty] private bool _servantCheckActiveAvatar = true;
    [ObservableProperty] private bool _servantCollectOpening;
    [ObservableProperty] private int _servantCollectBelow = 60;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SkillChargeEditorText), nameof(ProbeSkillChargeEditorText))]
    private double _servantChargeDelay = 0.6;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SkillChargeEditorText))]
    private string _servantSkillCharge = "";
    private string? _servantProbeSkillCharge;

    // 仅缺少新字段的旧配置需要复制一次。显式保存的空串表示单独恢复了默认动作。
    public string ServantProbeSkillCharge
    {
        get => _servantProbeSkillCharge ?? "";
        set
        {
            if (!SetProperty(ref _servantProbeSkillCharge, value)) return;
            _probeSkillCharge.Set(value);
            OnPropertyChanged(nameof(ProbeSkillChargeEditorText));
        }
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (_servantProbeSkillCharge == null) ServantProbeSkillCharge = ServantSkillCharge;
        if (_servantNormal != null && _servantSecondNormal == null)
            (ServantNormal, ServantSecondNormal) = ServantScript.MigrateNormal(_servantNormal);
    }

    [ObservableProperty] private double _servantCooldownForBurst = 5;
    [ObservableProperty] private double _servantBeforeCheck = 0.4;
    [ObservableProperty] private int _servantSkipCheckMaxVotes;
    [ObservableProperty] private int _servantTurnDegrees = 135;
    [ObservableProperty] private string _servantOpening = ServantScript.Opening;
    private string? _servantNormal;
    private string? _servantSecondNormal;

    public string ServantNormal
    {
        get => _servantNormal ?? ServantScript.Normal;
        set => SetProperty(ref _servantNormal, value);
    }

    public string ServantSecondNormal
    {
        get => _servantSecondNormal ?? ServantScript.SecondNormal;
        set => SetProperty(ref _servantSecondNormal, value);
    }

    [ObservableProperty] private string _servantSearch = ServantScript.Search;

    private int ChargeDelayMs => (int)Math.Round(Math.Clamp(ServantChargeDelay, 0, 10) * 1000);

    // 空值沿用旧版延迟设置。编辑框显示可直接修改的完整动作。
    [JsonIgnore]
    public string SkillChargeEditorText => string.IsNullOrWhiteSpace(ServantSkillCharge)
        ? ServantScript.DefaultSkillCharge(ChargeDelayMs) : ServantSkillCharge;

    [JsonIgnore]
    public string ProbeSkillChargeEditorText => string.IsNullOrWhiteSpace(ServantProbeSkillCharge)
        ? ServantScript.DefaultSkillCharge(ChargeDelayMs) : ServantProbeSkillCharge;

    private readonly SkillChargeScript _normalSkillCharge = new();
    private readonly SkillChargeScript _probeSkillCharge = new();

    partial void OnServantSkillChargeChanged(string value) => _normalSkillCharge.Set(value);

    private sealed class SkillChargeScript
    {
        private volatile Step[]? _steps;
        private string? _error;

        public void Set(string value)
        {
            _error = null;
            try
            {
                _steps = string.IsNullOrWhiteSpace(value) ? null : ServantScript.ParseSkillCharge(value);
            }
            catch (FormatException ex)
            {
                _error = ex.Message;
                _steps = null;
            }
        }

        public Func<Step[]?> Source(string trigger, Action<string> warn)
        {
            if (_error != null) warn($"仆人{trigger}的 E 接重击脚本无效，使用默认动作（{_error}）");
            return () => _steps;
        }
    }

    internal ServantOptions CreateServantOptions(Action<string> warn) => new(
        ServantScript.Load("开场普攻", ServantOpening, ServantScript.Opening, warn),
        ServantScript.Load("普攻单元一", ServantNormal, ServantScript.Normal, warn),
        ServantScript.Load("普攻单元二", ServantSecondNormal, ServantScript.SecondNormal, warn),
        ServantScript.Load("索敌判断", ServantSearch, ServantScript.Search, warn),
        ServantCollectOpening, Math.Clamp(ServantCollectBelow, 1, 200),
        Math.Clamp(ServantCooldownForBurst, 0, 30),
        (int)Math.Round(Math.Clamp(ServantBeforeCheck, 0, 10) * 1000),
        Math.Clamp(ServantTurnDegrees, 1, 180), ServantCheckActiveAvatar,
        ChargeDelayMs, Math.Clamp(ServantSkipCheckMaxVotes, 0, 4), ServantEnabled && ServantReuseDetection,
        _normalSkillCharge.Source("普攻减契", warn), _probeSkillCharge.Source("重击增契", warn),
        () => ServantLogEnabled);
}
