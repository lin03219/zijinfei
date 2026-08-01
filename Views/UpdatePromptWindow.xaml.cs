using System;
using System.IO;
using System.Linq;
using System.Windows;
using FundingRateMonitor.Services;

namespace FundingRateMonitor.Views;

/// <summary>更新确认弹窗：显示新版本信息，确认后下载替换</summary>
public partial class UpdatePromptWindow : Window
{
    private readonly ReleaseInfo _release;
    private readonly UpdateService _service;

    public UpdatePromptWindow(ReleaseInfo release, UpdateService service)
    {
        InitializeComponent();
        _release = release;
        _service = service;
        VersionText.Text = string.Format("发现新版本 {0}，当前版本 {1}，是否更新？",
            release.TagName, UpdateService.CurrentVersion);
        ReleaseNotesText.Text = string.IsNullOrWhiteSpace(release.Body)
            ? "（无更新说明）"
            : "更新说明：" + Environment.NewLine + release.Body;
    }

    private async void Yes_Click(object sender, RoutedEventArgs e)
    {
        YesButton.IsEnabled = false;
        NoButton.IsEnabled = false;
        DownloadProgress.Visibility = Visibility.Visible;
        try
        {
            var asset = _release.Assets.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            if (asset == null)
            {
                MessageBox.Show(this, "GitHub Release 中没有找到 exe 附件，请检查发布内容", "更新失败", MessageBoxButton.OK, MessageBoxImage.Warning);
                Close();
                return;
            }
            var newPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "FundingRateMonitor.new.exe");
            var progress = new Progress<double>(p => DownloadProgress.Value = p * 100);
            await _service.DownloadAsync(asset.DownloadUrl, newPath, progress);
            DownloadProgress.Value = 100;
            _service.ApplyUpdate(newPath);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "下载更新失败：" + ex.Message, "更新失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Close();
        }
    }

    private void No_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
