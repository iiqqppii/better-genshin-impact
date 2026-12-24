using System.Windows;
using System.Windows.Controls;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Servant;

namespace BetterGenshinImpact.View.Controls;

public partial class ServantSettings : UserControl
{
    public ServantSettings() => InitializeComponent();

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
