using System;
using System.IO;
using System.Text.Json;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

public static class ConfigService
{
    private static readonly string ConfigPath = Path.Combine(
        AppDomain.CurrentDomain.BaseDirectory, "appsettings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                    return cfg;
            }
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(ConfigPath + ".log", $"[{DateTime.Now:HH:mm:ss}] Load失败: {ex.GetType().Name} - {ex.Message}{Environment.NewLine}"); } catch { }
        }

        // 首次运行（或配置文件丢了）：主动写出一份默认配置，
        // 这样用户拿到 exe 后能直接编辑它填 API Key / 飞书地址，而不是面对一个空目录无从下手。
        var fresh = new AppConfig();
        try { Save(fresh); } catch { }
        return fresh;
    }

    public static void Save(AppConfig config)
    {
        try
        {
            // 读取磁盘已有配置
            AppConfig existing;
            if (File.Exists(ConfigPath))
            {
                var oldJson = File.ReadAllText(ConfigPath);
                existing = JsonSerializer.Deserialize<AppConfig>(oldJson, JsonOptions) ?? new AppConfig();
            }
            else { existing = new AppConfig(); }

            // 空值保护：API Key 新值为空则保留旧值
            if (string.IsNullOrWhiteSpace(config.BinanceApiKey) && !string.IsNullOrWhiteSpace(existing.BinanceApiKey))
                config.BinanceApiKey = existing.BinanceApiKey;
            if (string.IsNullOrWhiteSpace(config.BinanceApiSecret) && !string.IsNullOrWhiteSpace(existing.BinanceApiSecret))
                config.BinanceApiSecret = existing.BinanceApiSecret;
            if (string.IsNullOrWhiteSpace(config.BybitApiKey) && !string.IsNullOrWhiteSpace(existing.BybitApiKey))
                config.BybitApiKey = existing.BybitApiKey;
            if (string.IsNullOrWhiteSpace(config.BybitApiSecret) && !string.IsNullOrWhiteSpace(existing.BybitApiSecret))
                config.BybitApiSecret = existing.BybitApiSecret;
            if (string.IsNullOrWhiteSpace(config.OkxApiKey) && !string.IsNullOrWhiteSpace(existing.OkxApiKey))
                config.OkxApiKey = existing.OkxApiKey;
            if (string.IsNullOrWhiteSpace(config.OkxApiSecret) && !string.IsNullOrWhiteSpace(existing.OkxApiSecret))
                config.OkxApiSecret = existing.OkxApiSecret;
            if (string.IsNullOrWhiteSpace(config.OkxPassphrase) && !string.IsNullOrWhiteSpace(existing.OkxPassphrase))
                config.OkxPassphrase = existing.OkxPassphrase;
            if (string.IsNullOrWhiteSpace(config.KucoinApiKey) && !string.IsNullOrWhiteSpace(existing.KucoinApiKey))
                config.KucoinApiKey = existing.KucoinApiKey;
            if (string.IsNullOrWhiteSpace(config.KucoinApiSecret) && !string.IsNullOrWhiteSpace(existing.KucoinApiSecret))
                config.KucoinApiSecret = existing.KucoinApiSecret;
            if (string.IsNullOrWhiteSpace(config.GateApiKey) && !string.IsNullOrWhiteSpace(existing.GateApiKey))
                config.GateApiKey = existing.GateApiKey;
            if (string.IsNullOrWhiteSpace(config.GateApiSecret) && !string.IsNullOrWhiteSpace(existing.GateApiSecret))
                config.GateApiSecret = existing.GateApiSecret;
            if (string.IsNullOrWhiteSpace(config.BitgetApiKey) && !string.IsNullOrWhiteSpace(existing.BitgetApiKey))
                config.BitgetApiKey = existing.BitgetApiKey;
            if (string.IsNullOrWhiteSpace(config.BitgetApiSecret) && !string.IsNullOrWhiteSpace(existing.BitgetApiSecret))
                config.BitgetApiSecret = existing.BitgetApiSecret;

            // 结算周期空值保护
            MergeSettle(config.BinanceSettlementPoll, existing.BinanceSettlementPoll);
            MergeSettle(config.BybitSettlementPoll, existing.BybitSettlementPoll);
            MergeSettle(config.OkxSettlementPoll, existing.OkxSettlementPoll);
            MergeSettle(config.KucoinSettlementPoll, existing.KucoinSettlementPoll);

            var json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(ConfigPath + ".log", $"[{DateTime.Now:HH:mm:ss}] Save失败: {ex.GetType().Name} - {ex.Message}{Environment.NewLine}"); } catch { }
        }
    }

    private static void MergeSettle(SettlementPollConfig target, SettlementPollConfig source)
    {
        if (!target.StartMinute.HasValue) target.StartMinute = source.StartMinute;
        if (!target.StartSecond.HasValue) target.StartSecond = source.StartSecond;
        if (!target.EndMinute.HasValue) target.EndMinute = source.EndMinute;
        if (!target.EndSecond.HasValue) target.EndSecond = source.EndSecond;
    }
}