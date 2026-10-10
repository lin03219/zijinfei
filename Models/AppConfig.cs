namespace FundingRateMonitor.Models;

/// <summary>
/// 锻婅瑙勫垯閰嶇疆
/// </summary>
public class AlertRuleConfig
{
    /// <summary>璐圭巼缁濆鍊奸槇鍊煎憡璀?/summary>
    public bool AbsoluteThresholdEnabled { get; set; } = false;
    public decimal AbsoluteThreshold { get; set; } = 0.50m;

    /// <summary>鐩搁偦涓ゆ鍙樺姩骞呭害鍛婅</summary>
    public bool ChangeThresholdEnabled { get; set; } = false;
    public decimal ChangeThreshold { get; set; } = 0.10m;

    /// <summary>姝ｈ礋缈昏浆鍛婅</summary>
    public bool SignFlipEnabled { get; set; } = false;

    /// <summary>璺ㄦ墍鏈€澶т环宸憡璀?/summary>
    public bool CrossExchangeSpreadEnabled { get; set; } = false;
    public decimal CrossExchangeSpreadThreshold { get; set; } = 0.05m;

    /// <summary>鍛婅鍐峰嵈</summary>
    public bool CooldownEnabled { get; set; } = false;
    public int CooldownSeconds { get; set; } = 60;

    /// <summary>缁撶畻鍓嶆彁閱?/summary>
    public bool SettlementReminderEnabled { get; set; } = false;
    public int SettlementReminderMinutes { get; set; } = 5;


    /// <summary>鎸囧畾甯佺鍛婅</summary>
    public bool SpecifiedCoinsEnabled { get; set; } = false;
    public string SpecifiedCoins { get; set; } = string.Empty;
    /// <summary>鎸囧畾浜ゆ槗鎵€鍛婅杩囨护</summary>
    public bool ExchangeFilterEnabled { get; set; } = false;
    public bool BinanceAlert { get; set; } = true;
    public bool BybitAlert { get; set; } = true;
    public bool OkxAlert { get; set; } = true;
    public bool KucoinAlert { get; set; } = true;

    /// <summary>寮圭獥閫氱煡</summary>
    public bool PopupNotify { get; set; } = true;

    /// <summary>澹伴煶鎾姤</summary>
    public bool SoundNotify { get; set; } = false;
    public int SoundVolume { get; set; } = 80;
}

/// <summary>
/// 币安公告配置
/// </summary>
public class AnnounceConfig
{
    /// <summary>公告轮询间隔（秒）</summary>
    public double PollingInterval { get; set; } = 1.0;
    /// <summary>公告筛选关键词</summary>
    public List<string> Keywords { get; set; } = new()
    {
        "上线", "新增", "新合约", "将开放", "即将上线",
        "下架", "移除", "停止交易", "下币",
        "合约", "杠杆", "倍数", "仓位",
        "调整", "变更", "修改", "降低",
        "延迟", "维护", "推迟", "暂停"
    };

    /// <summary>韩国交易所公告筛选关键词（Upbit + Bithumb 共用）</summary>
    public List<string> KoreaKeywords { get; set; } = new()
    {
        "上线", "新增", "交易支持", "将开放",
        "下架", "终止", "停止", "移除",
        "暂停", "恢复", "延迟", "维护",
        "变更", "调整", "充提", "网络"
    };
    /// <summary>韩国轰炸关键词（命中后反复推送飞书+醒目弹窗）</summary>
    public List<string> KoreaBombKeywords { get; set; } = new()
    {
        "KRW", "市场数字", "资产新增", "交易支持"
    };
    /// <summary>轰炸推送频率（次/秒）</summary>
    public double KoreaBombFrequency { get; set; } = 5.0;
    /// <summary>轰炸持续总秒数</summary>
    public int KoreaBombDurationSec { get; set; } = 10;
    /// <summary>命中关键词时声音提醒</summary>
    public bool SoundEnabled { get; set; } = true;
    /// <summary>命中关键词时托盘通知</summary>
    public bool TrayNotify { get; set; } = true;
    /// <summary>命中关键词时自动弹出公告窗口</summary>
    public bool AutoPopup { get; set; } = false;
    /// <summary>飞书机器人 Webhook URL（命中关键词时推送）</summary>
    public string FeishuWebhook { get; set; } = "";
    /// <summary>百度翻译 APP ID</summary>
    public string BaiduAppId { get; set; } = "";
    /// <summary>百度翻译密钥</summary>
    public string BaiduSecret { get; set; } = "";
    /// <summary>阿里云 AccessKey ID</summary>
    public string AliyunAccessKeyId { get; set; } = "";
    /// <summary>阿里云 AccessKey Secret</summary>
    public string AliyunAccessKeySecret { get; set; } = "";
    /// <summary>有道智云 APP ID</summary>
    public string YoudaoAppId { get; set; } = "";
    /// <summary>有道智云密钥</summary>
    public string YoudaoAppSecret { get; set; } = "";
    /// <summary>腾讯云 SecretId</summary>
    public string TencentSecretId { get; set; } = "";
    /// <summary>腾讯云 SecretKey</summary>
    public string TencentSecretKey { get; set; } = "";

}

/// <summary>
/// 搴旂敤璁剧疆
/// </summary>

/// <summary>
/// 资金费结算周期轮询配置
/// </summary>
public class SettlementPollConfig
{
    public bool Enabled { get; set; }
    public double IntervalSeconds { get; set; } = 1;
    public int? StartMinute { get; set; }
    public int? StartSecond { get; set; }
    public int? EndMinute { get; set; }
    public int? EndSecond { get; set; }
}

public class AppConfig
{
    public bool ShowPredictedRate { get; set; } = true;
    public bool FlashOnChange { get; set; } = true;
    public int MaxRateRows { get; set; } = 5;
    public double BinancePollingInterval { get; set; } = 1.0;
    public double KucoinPollingInterval { get; set; } = 1.0;
    public double KucoinPremiumPollingInterval { get; set; } = 3.0;
    public bool SoundEnabled { get; set; } = true;
    public int SoundVolume { get; set; } = 80;
    public string? ProxyAddress { get; set; }
    public bool ProxyEnabled { get; set; } = false;

    public bool BinanceEnabled { get; set; } = true;
    public bool BybitEnabled { get; set; } = true;
    public bool OkxEnabled { get; set; } = true;
    public bool KucoinEnabled { get; set; } = true;

    public AlertRuleConfig AlertRules { get; set; } = new();

    // ==================== 链上监控 ====================
    /// <summary>是否启用链上大额转账监控（跟随坑位币种自动开始，无需手工维护地址）</summary>
    public bool ChainMonitorEnabled { get; set; } = true;
    /// <summary>大额阈值（USD），低于该值的事件不进入流水</summary>
    public decimal ChainBigThresholdUsd { get; set; } = 100000m;
    /// <summary>主指标只统计热钱包/归集（排除交易所的每用户充值地址，即散户噪音）</summary>
    public bool ChainHotOnly { get; set; } = true;
    /// <summary>加入坑位时回溯最近多少小时的大额明细（0 = 不回溯）。
    /// 注：公共免费节点只保留约 1 天历史日志（实测 publicnode 距 10,000 块即 403），
    /// 所以这个值超过 24 基本没有额外效果。</summary>
    public int ChainBackfillHours { get; set; } = 24;
    /// <summary>链上明细本地保留天数（默认 15，设置里可改）。实测约 470 字节/行含索引，
    /// 15 天 ≈ 70MB、30 天 ≈ 140MB 上限，磁盘压力都很小。
    /// 因为只能补到最近 24 小时，本地数据是靠"持续运行"攒出来的，留得越久越有价值。</summary>
    public int ChainRetainDays { get; set; } = 15;
    /// <summary>回溯时每个币最多保留多少条（攒够就停，避免高频币把窗口淹没）</summary>
    public int ChainBackfillMax { get; set; } = 200;
    // 注：散户充值不设开关 —— 恒定进流水且单独一派（归集/净额都不含它）
    /// <summary>Etherscan API Key（选填；用于将来的历史回溯，当前仅保存）</summary>
    public string EtherscanApiKey { get; set; } = "";

    // 飞书提醒（告警触发时推送到飞书机器人）
    public bool FeishuReminderEnabled { get; set; } = false;
    public string FeishuWebhook { get; set; } = "";
    /// <summary>飞书机器人签名密钥（机器人开启“签名校验”时必填，未开启留空）</summary>
    /// <summary>飞书持续提醒间隔（秒）：条件满足时每 N 秒推一次</summary>
    public int FeishuReminderInterval { get; set; } = 1;
    public string FeishuWebhookSecret { get; set; } = "";

    // API 密钥（选填，用于查询全仓/逐仓/开关提等详细信息）
    public string BinanceApiKey { get; set; } = "";
    public string BinanceApiSecret { get; set; } = "";
    public string BybitApiKey { get; set; } = "";
    public string BybitApiSecret { get; set; } = "";
    public string OkxApiKey { get; set; } = "";
    public string OkxApiSecret { get; set; } = "";
    public string OkxPassphrase { get; set; } = "";
    public string KucoinApiKey { get; set; } = "";
    public string KucoinApiSecret { get; set; } = "";
    public string GateApiKey { get; set; } = "";
    public string GateApiSecret { get; set; } = "";
    public string BitgetApiKey { get; set; } = "";
    public string BitgetApiSecret { get; set; } = "";
    /// <summary>CoinMarketCap API Key（币种详情市值数据源，币安口径）</summary>

    public AnnounceConfig Announce { get; set; } = new();

    // 资金费结算周期轮询配置
    public SettlementPollConfig BinanceSettlementPoll { get; set; } = new() { Enabled = true, StartMinute = 0, StartSecond = 0, EndMinute = 3, EndSecond = 0 };
    public SettlementPollConfig BybitSettlementPoll { get; set; } = new() { Enabled = true, StartMinute = 0, StartSecond = 0, EndMinute = 3, EndSecond = 0 };
    public SettlementPollConfig OkxSettlementPoll { get; set; } = new() { Enabled = true, StartMinute = 0, StartSecond = 0, EndMinute = 3, EndSecond = 0 };
    public SettlementPollConfig KucoinSettlementPoll { get; set; } = new() { Enabled = true, StartMinute = 0, StartSecond = 0, EndMinute = 59, EndSecond = 59 };

    // 指数成分变化提醒（飞书推送）
    public IndexAlertConfig IndexAlert { get; set; } = new();

    /// <summary>
    /// 指数成分窗口里被「隐藏」的交易所（"币安" / "Bybit" / "OKX" / "KuCoin"）。
    /// 空 = 四家全显示。隐藏后剩下的卡片会自动重排，把高度让给成分表。
    /// </summary>
    public System.Collections.Generic.List<string> IndexHiddenExchanges { get; set; } = new();

    /// <summary>指数成分窗口是否置顶（盯盘时不让别的窗口盖住）。</summary>
    public bool IndexWindowTopmost { get; set; } = false;

    /// <summary>
    /// 上次数据库清理时间（清链上过期明细）。
    /// 默认 MinValue = 首次启动就会清一次；之后距上次超过 24 小时才再清。
    /// </summary>
    public System.DateTime LastDbCleanupAt { get; set; } = System.DateTime.MinValue;
}

/// <summary>指数成分变化提醒的配置。</summary>
public class IndexAlertConfig
{
    /// <summary>总开关。</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>推送地址；留空则复用主飞书机器人（<see cref="AppConfig.FeishuWebhook"/>）。</summary>
    public string FeishuWebhook { get; set; } = "";

    /// <summary>签名密钥；留空则复用主飞书的（<see cref="AppConfig.FeishuWebhookSecret"/>）。</summary>
    public string FeishuSecret { get; set; } = "";

    /// <summary>后台自动检测：成分窗口关掉后，也定时检查坑位里的币。</summary>
    public bool BackgroundCheck { get; set; } = false;

    /// <summary>后台检测间隔（分钟）。</summary>
    public int BackgroundIntervalMinutes { get; set; } = 30;

    /// <summary>
    /// 权重变化超过这个百分点才算「变化」。
    /// 0.01 = 只要有实质变动就算，不做人为过滤（老板 2026-09-28 定：不要阈值）。
    /// </summary>
    public decimal WeightChangeThreshold { get; set; } = 0.01m;

    /// <summary>
    /// 同一内容多少秒内不重复推送。0 = 不去重
    /// （底层 FeishuService 仍有 5 秒硬保护，只为防连发，不影响正常提醒）。
    /// </summary>
    public int DedupSeconds { get; set; } = 0;

    // ---- 每家交易所 × 两类事件的开关 ----
    public bool BinanceComponentChange { get; set; } = true;
    public bool BinanceWeightChange { get; set; } = false;

    public bool BybitComponentChange { get; set; } = false;
    public bool BybitWeightChange { get; set; } = false;

    public bool OkxComponentChange { get; set; } = true;
    public bool OkxWeightChange { get; set; } = false;

    public bool KucoinComponentChange { get; set; } = true;
    public bool KucoinWeightChange { get; set; } = false;

    /// <summary>「成分变化」开关（成分市场增删，含平台数变化）。</summary>
    public bool IsComponentEnabled(string exchange) => exchange switch
    {
        "币安" => BinanceComponentChange,
        "Bybit" => BybitComponentChange,
        "OKX" => OkxComponentChange,
        "KuCoin" => KucoinComponentChange,
        _ => false,
    };

    /// <summary>「权重变化」开关。</summary>
    public bool IsWeightEnabled(string exchange) => exchange switch
    {
        "币安" => BinanceWeightChange,
        "Bybit" => BybitWeightChange,
        "OKX" => OkxWeightChange,
        "KuCoin" => KucoinWeightChange,
        _ => false,
    };
}
