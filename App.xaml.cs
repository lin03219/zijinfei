using System.Windows;
using FundingRateMonitor.Converters;

namespace FundingRateMonitor;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Resources.Add("RateColorConverter", new RateColorConverter());
        Resources.Add("BoolToVisibility", new BoolToVisibilityConverter());
        Resources.Add("DirectionTextConverter", new DirectionTextConverter());
        Resources.Add("DirectionColorConverter", new DirectionColorConverter());
        Resources.Add("PremiumColorConverter", new PremiumColorConverter());
        Resources.Add("StringToBrush", new StringToBrushConverter());
        Resources.Add("StrEqToVis", new StringEqualsToVisibilityConverter());
        Resources.Add("ChangeColor", new ChangeColorConverter());
        Resources.Add("PctW", new PercentWidthConverter());
    }
}
