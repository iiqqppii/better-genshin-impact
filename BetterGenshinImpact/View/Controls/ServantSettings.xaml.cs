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
        if (SkillChargeStatus == null || DataContext is not AutoFightConfig config) return;
        SkillChargeStatus.Text = SkillChargeEditor.Text.ReplaceLineEndings() == config.SkillChargeEditorText.ReplaceLineEndings()
            ? "" : I18nService.Instance.Translate("修改尚未应用，当前仍使用原动作。");
    }

    private void ApplySkillCharge(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AutoFightConfig config) return;
        string script = SkillChargeEditor.Text.Trim();
        try
        {
            ServantScript.ParseSkillCharge(script);
        }
        catch (FormatException ex)
        {
            SkillChargeStatus.Text = I18nService.Instance.Translate("脚本无效，保留原动作。") + ex.Message;
            return;
        }
        config.ServantSkillCharge = script;
        SkillChargeStatus.Text = I18nService.Instance.Translate("已应用，从下一次 E 接重击生效。");
    }

    private void ResetSkillCharge(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AutoFightConfig config) return;
        config.ServantSkillCharge = "";
        SkillChargeEditor.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
        SkillChargeStatus.Text = I18nService.Instance.Translate("已恢复默认连招，使用上方的重击间隔。");
    }

    private void ResetOpening(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config) config.ServantOpening = ServantScript.Opening;
    }

    private void ResetNormal(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config) config.ServantNormal = ServantScript.Normal;
    }

    private void ResetSearch(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config) config.ServantSearch = ServantScript.Search;
    }
}
