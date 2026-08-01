using System.Windows;

namespace FundingRateMonitor.Views;

public partial class CoinAnalysisWindow : Window
{
    public CoinAnalysisWindow()
    {
        InitializeComponent();
    }

    private void HolderLink_Click(object sender, System.Windows.Navigation.RequestNavigateEventArgs e)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); }
        catch { }
        e.Handled = true;
    }
}