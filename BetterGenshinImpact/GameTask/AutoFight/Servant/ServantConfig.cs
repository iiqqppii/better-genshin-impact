using System;
using System.Text.Json.Serialization;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.GameTask.AutoFight;

public partial class AutoFightConfig
{
    [ObservableProperty] private bool _servantEnabled;
    [ObservableProperty] private bool _servantReuseDetection;
    [ObservableProperty] private bool _servantCheckActiveAvatar = true;
    [ObservableProperty] private bool _servantCollectOpening;
    [ObservableProperty] private int _servantCollectBelow = 60;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SkillChargeEditorText))]
    private double _servantChargeDelay = 0.6;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SkillChargeEditorText))]
    private string _servantSkillCharge = "";
    [ObservableProperty] private double _servantCooldownForBurst = 5;
    [ObservableProperty] private double _servantBeforeCheck = 0.4;
    [ObservableProperty] private int _servantSkipCheckMaxVotes;
    [ObservableProperty] private int _servantTurnDegrees = 135;
    [ObservableProperty] private string _servantOpening = ServantScript.Opening;
    [ObservableProperty] private string _servantNormal = ServantScript.Normal;
    [ObservableProperty] private string _servantSearch = ServantScript.Search;

    private int ChargeDelayMs => (int)Math.Round(Math.Clamp(ServantChargeDelay, 0, 10) * 1000);

    // 空值沿用旧版延迟设置。编辑框显示可直接修改的完整动作。
    [JsonIgnore]
    public string SkillChargeEditorText => string.IsNullOrWhiteSpace(ServantSkillCharge)
        ? ServantScript.DefaultSkillCharge(ChargeDelayMs) : ServantSkillCharge;

    private volatile Step[]? _skillChargeSteps;
    private string? _skillChargeError;

    partial void OnServantSkillChargeChanged(string value)
    {
        _skillChargeError = null;
        try
        {
            _skillChargeSteps = string.IsNullOrWhiteSpace(value) ? null : ServantScript.ParseSkillCharge(value);
        }
        catch (FormatException ex)
        {
            _skillChargeError = ex.Message;
            _skillChargeSteps = null;
        }
    }

    private Func<Step[]?> SkillChargeSource(Action<string> warn)
    {
        if (_skillChargeError != null) warn($"仆人 E 接重击脚本无效，使用默认动作（{_skillChargeError}）");
        return () => _skillChargeSteps;
    }

    internal ServantOptions CreateServantOptions(Action<string> warn) => new(
        ServantScript.Load("开场普攻", ServantOpening, ServantScript.Opening, warn),
        ServantScript.Load("主循环普攻", ServantNormal, ServantScript.Normal, warn),
        ServantScript.Load("索敌判断", ServantSearch, ServantScript.Search, warn),
        ServantCollectOpening, Math.Clamp(ServantCollectBelow, 1, 200),
        Math.Clamp(ServantCooldownForBurst, 0, 30),
        (int)Math.Round(Math.Clamp(ServantBeforeCheck, 0, 10) * 1000),
        Math.Clamp(ServantTurnDegrees, 1, 180), ServantCheckActiveAvatar,
        ChargeDelayMs, Math.Clamp(ServantSkipCheckMaxVotes, 0, 4), ServantEnabled && ServantReuseDetection,
        SkillChargeSource(warn));
}
