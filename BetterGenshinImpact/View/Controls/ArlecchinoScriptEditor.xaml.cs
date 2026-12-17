using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.GameTask.AutoFight;

namespace BetterGenshinImpact.View.Controls;

public partial class ArlecchinoScriptEditor : UserControl
{
    public ArlecchinoScriptEditor() => InitializeComponent();

    private void ResetSearch_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config)
            config.ArlecchinoSearchScript = ArlecchinoActionScript.DefaultSearch;
    }

    private void ResetNormal_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is AutoFightConfig config)
            config.ArlecchinoNormalScript = ArlecchinoActionScript.DefaultNormal;
    }
}
