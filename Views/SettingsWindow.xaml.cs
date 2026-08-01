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
            }
        }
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
    }

    private static void SetPwd(PasswordBox pwd, string value)
    {
        pwd.Password = value ?? "";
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
