using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FundingRateMonitor.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => SyncAllPwdFromBinding();
    }

    private void ApiPwd_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox pwd && DataContext is ViewModels.SettingsViewModel vm)
        {
            switch (pwd.Tag as string)
            {
                case "BinanceKey": vm.BinanceApiKey = pwd.Password; break;
                case "BinanceSecret": vm.BinanceApiSecret = pwd.Password; break;
                case "BybitKey": vm.BybitApiKey = pwd.Password; break;
                case "BybitSecret": vm.BybitApiSecret = pwd.Password; break;
                case "OkxKey": vm.OkxApiKey = pwd.Password; break;
                case "OkxSecret": vm.OkxApiSecret = pwd.Password; break;
                case "OkxPassphrase": vm.OkxPassphrase = pwd.Password; break;
                case "KucoinKey": vm.KucoinApiKey = pwd.Password; break;
                case "KucoinSecret": vm.KucoinApiSecret = pwd.Password; break;
                case "GateKey": vm.GateApiKey = pwd.Password; break;
                case "GateSecret": vm.GateApiSecret = pwd.Password; break;
                case "BitgetKey": vm.BitgetApiKey = pwd.Password; break;
                case "BitgetSecret": vm.BitgetApiSecret = pwd.Password; break;
                case "EtherscanKey": vm.EtherscanApiKey = pwd.Password; break;
            }
        }
    }

    /// <summary>联网重抓交易所地址表（eth-labels 开源数据集的 GitHub 源，免密钥，合并式更新）</summary>
    private async void RefreshLabels_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn) return;
        btn.IsEnabled = false;
        LabelHint.Text = "正在下载地址表（约 12MB，只占内存不落盘）…";
        try
        {
            var svc = new Services.ChainMonitorService(new Models.AppConfig(), null);
            var n = await svc.RefreshLabelTableAsync();
            LabelHint.Text = n > 0 ? $"更新完成：新增 {n:N0} 个地址" : "无新增（或下载失败），已保持原表";
        }
        catch (System.Exception ex)
        {
            LabelHint.Text = "失败：" + ex.GetType().Name;
        }
        finally { btn.IsEnabled = true; }
    }

    private void SyncAllPwdFromBinding()
    {
        if (DataContext is not ViewModels.SettingsViewModel vm) return;
        SetPwd(BinanceKeyPwd, vm.BinanceApiKey);
        SetPwd(BinanceSecretPwd, vm.BinanceApiSecret);
        SetPwd(BybitKeyPwd, vm.BybitApiKey);
        SetPwd(BybitSecretPwd, vm.BybitApiSecret);
        SetPwd(OkxKeyPwd, vm.OkxApiKey);
        SetPwd(OkxSecretPwd, vm.OkxApiSecret);
        SetPwd(OkxPassphrasePwd, vm.OkxPassphrase);
        SetPwd(KucoinKeyPwd, vm.KucoinApiKey);
        SetPwd(KucoinSecretPwd, vm.KucoinApiSecret);
        SetPwd(GateKeyPwd, vm.GateApiKey);
        SetPwd(GateSecretPwd, vm.GateApiSecret);
        SetPwd(BitgetKeyPwd, vm.BitgetApiKey);
        SetPwd(BitgetSecretPwd, vm.BitgetApiSecret);
        SetPwd(EtherscanKeyPwd, vm.EtherscanApiKey);
        LabelHint.Text = Services.ChainMonitorService.LabelTableInfo();
    }

    private static void SetPwd(PasswordBox pwd, string value)
    {
        pwd.Password = value ?? "";
    }

    private async void FeishuTest_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.SettingsViewModel vm) return;
        if (string.IsNullOrWhiteSpace(vm.FeishuWebhook))
        {
            MessageBox.Show("请先填写飞书 Webhook 地址", "飞书提醒", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var (ok, detail) = await Services.FeishuService.TestAsync(vm.FeishuWebhook, vm.FeishuWebhookSecret);
        MessageBox.Show(ok ? "测试消息已发送，请到飞书群查看" : "发送失败：" + detail, "飞书提醒",
                        MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }


    private void ToggleEye_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        var pwd = FindName(tag + "Pwd") as PasswordBox;
        var txt = FindName(tag + "Txt") as TextBox;
        if (pwd == null || txt == null) return;
        if (pwd.Visibility == Visibility.Visible)
        {
            pwd.Visibility = Visibility.Collapsed;
            txt.Visibility = Visibility.Visible;
            btn.Content = "🙈";
        }
        else
        {
            txt.Visibility = Visibility.Collapsed;
            pwd.Visibility = Visibility.Visible;
            btn.Content = "👁";
        }
    }

}
