using System;
using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Servant;
using BetterGenshinImpact.Service.I18n;

namespace BetterGenshinImpact.View.Controls;

public partial class ServantSettings : UserControl
{
    public ServantSettings() => InitializeComponent();

    private void SkillChargeEdited(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox editor || DataContext is not AutoFightConfig config) return;
        bool probe = editor == ProbeSkillChargeEditor;
        var status = probe ? ProbeSkillChargeStatus : SkillChargeStatus;
        if (status == null) return;
        var applied = probe ? config.ProbeSkillChargeEditorText : config.SkillChargeEditorText;
        status.Text = editor.Text.ReplaceLineEndings() == applied.ReplaceLineEndings()
            ? "" : I18nService.Instance.Translate("修改尚未应用，当前仍使用原动作。");
    }

    private void ApplyProbeSkillCharge(object sender, RoutedEventArgs e) => UpdateSkillCharge(true, false);
    private void ResetProbeSkillCharge(object sender, RoutedEventArgs e) => UpdateSkillCharge(true, true);
    private void ApplySkillCharge(object sender, RoutedEventArgs e) => UpdateSkillCharge(false, false);
    private void ResetSkillCharge(object sender, RoutedEventArgs e) => UpdateSkillCharge(false, true);

    private void UpdateSkillCharge(bool probe, bool reset)
    {
        if (DataContext is not AutoFightConfig config) return;
        var editor = probe ? ProbeSkillChargeEditor : SkillChargeEditor;
        var status = probe ? ProbeSkillChargeStatus : SkillChargeStatus;
        string script = reset ? "" : editor.Text.Trim();
        try
        {
            if (!reset) ServantScript.ParseSkillCharge(script);
        }
        catch (FormatException ex)
        {
            status.Text = I18nService.Instance.Translate("脚本无效，保留原动作。") + ex.Message;
            return;
        }
        if (probe) config.ServantProbeSkillCharge = script;
        else config.ServantSkillCharge = script;
        editor.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        status.Text = I18nService.Instance.Translate(reset
            ? "已恢复默认连招，使用上方的重击间隔。" : "已应用，从下一次对应连招生效。");
    }

    private void ResetOpening(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config) config.ServantOpening = ServantScript.Opening;
    }

    private void ResetNormal(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config) config.ServantNormal = ServantScript.Normal;
    }

    private void ResetSecondNormal(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config) config.ServantSecondNormal = ServantScript.SecondNormal;
    }

    private void ResetSearch(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config) config.ServantSearch = ServantScript.Search;
    }
}
