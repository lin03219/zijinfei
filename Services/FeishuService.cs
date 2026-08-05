using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using FundingRateMonitor.Models;

namespace FundingRateMonitor.Services;

/// <summary>
/// 飞书机器人推送：告警触发时发送卡片消息到 Webhook
/// 支持机器人开启“签名校验”（加签）时的 timestamp + sign 签名
/// </summary>
public static class FeishuService
{
    private static readonly HttpClient _http = new();
    private static readonly Dictionary<string, DateTime> _lastSent = new();
    private static readonly object _lock = new();

    private const string WebhookPrefix = "https://open.feishu.cn/open-apis/bot/v2/hook/";

    /// <summary>同一内容在间隔秒数内不重复推送，防止持续触发刷屏</summary>
    public static void Push(string webhook, string secret, string text, int dedupSeconds = 60)
    {
        if (string.IsNullOrWhiteSpace(webhook) || string.IsNullOrWhiteSpace(text)) return;

        lock (_lock)
        {
            if (_lastSent.TryGetValue(text, out var last) &&
                (DateTime.Now - last).TotalSeconds < Math.Max(5, dedupSeconds))
                return;
            _lastSent[text] = DateTime.Now;
            if (_lastSent.Count > 200) _lastSent.Clear();
        }

        _ = Task.Run(() => PostAsync(webhook.Trim(), secret?.Trim() ?? "",
            new Dictionary<string, object?>
            {
                ["msg_type"] = "text",
                ["content"] = new { text }
            }));
    }

    /// <summary>以卡片形式推送告警（溢价预警/资金费告警/跨所价差）</summary>
    public static void PushCard(string webhook, string secret, AlertInfo info, int dedupSeconds = 60)
    {
        if (string.IsNullOrWhiteSpace(webhook) || info == null) return;

        var key = $"card|{info.Type}|{info.Symbol}|{info.Exchange}|{info.Condition}|{info.Current}";
        lock (_lock)
        {
            if (_lastSent.TryGetValue(key, out var last) &&
                (DateTime.Now - last).TotalSeconds < Math.Max(5, dedupSeconds))
                return;
            _lastSent[key] = DateTime.Now;
            if (_lastSent.Count > 200) _lastSent.Clear();
        }

        _ = Task.Run(() => PostAsync(webhook.Trim(), secret?.Trim() ?? "", BuildCardPayload(info)));
    }

    /// <summary>发送测试卡片，返回结果和详细说明（供设置窗口“测试”按钮使用）</summary>
    public static async Task<(bool Ok, string Detail)> TestAsync(string webhook, string secret)
    {
        webhook = webhook?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(webhook)) return (false, "Webhook 地址为空");
        if (!webhook.StartsWith(WebhookPrefix, StringComparison.OrdinalIgnoreCase))
            return (false, "地址格式不正确，应为飞书机器人 Webhook：\n" + WebhookPrefix + "xxxxxxxx");

        var info = new AlertInfo
        {
            Type = AlertType.Premium,
            Symbol = "MMT",
            Exchange = "币安",
            Condition = "点差 ≥ 0.30%",
            Current = "+0.40%",
            Time = DateTime.Now
        };
        return await PostAsync(webhook, secret?.Trim() ?? "", BuildCardPayload(info));
    }

    /// <summary>构建 interactive 卡片消息体（红=溢价、蓝=资金费、橙=跨所价差）</summary>
    private static Dictionary<string, object?> BuildCardPayload(AlertInfo info)
    {
        var (title, template) = info.Type switch
        {
            AlertType.Premium => ("⚠️ 溢价预警", "red"),
            AlertType.FundingRate => ("💰 资金费告警", "blue"),
            AlertType.CrossSpread => ("📊 跨所价差", "orange"),
            _ => ("🔔 告警提醒", "grey")
        };

        var elements = new List<object?>
        {
            new
            {
                tag = "div",
                fields = new object[]
                {
                    new { is_short = true, text = new { tag = "lark_md", content = "**币种**\n" + info.Symbol } },
                    new { is_short = true, text = new { tag = "lark_md", content = "**交易所**\n" + info.Exchange } }
                }
            },
            new
            {
                tag = "div",
                fields = new object[]
                {
                    new { is_short = true, text = new { tag = "lark_md", content = "**触发条件**\n" + info.Condition } },
                    new { is_short = true, text = new { tag = "lark_md", content = "**当前值**\n" + Colorize(info.Current) } }
                }
            },
            new { tag = "hr" },
            new
            {
                tag = "note",
                elements = new object[] { new { tag = "plain_text", content = info.Time.ToString("yyyy-MM-dd HH:mm:ss") } }
            }
        };

        return new Dictionary<string, object?>
        {
            ["msg_type"] = "interactive",
            ["card"] = new
            {
                header = new
                {
                    title = new { tag = "plain_text", content = title },
                    template
                },
                elements
            }
        };
    }

    /// <summary>按正负给当前值着色，与主窗口颜色一致（正=绿、负=红）</summary>
    private static string Colorize(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return value;
        var v = value.Trim();
        if (v.StartsWith('+')) return $"<font color='#00A000'>{v}</font>";
        if (v.StartsWith('-')) return $"<font color='#D00000'>{v}</font>";
        return v;
    }

    private static async Task<(bool Ok, string Detail)> PostAsync(string webhook, string secret, Dictionary<string, object?> payload)
    {
        try
        {
            // 机器人开启“签名校验”时需携带时间戳和签名
            if (!string.IsNullOrWhiteSpace(secret))
            {
                var timestamp = DateTimeOffset.Now.ToUnixTimeSeconds().ToString();
                payload["timestamp"] = timestamp;
                payload["sign"] = Sign(timestamp, secret);
            }

            var json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(webhook, content);
            var body = await resp.Content.ReadAsStringAsync();

            if (!resp.IsSuccessStatusCode)
                return (false, $"HTTP {(int)resp.StatusCode}");

            // 飞书 webhook 失败时也常返回 HTTP 200，错误码在 body 的 code/StatusCode 字段里
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;

                if (root.TryGetProperty("code", out var codeProp) && codeProp.TryGetInt32(out var code))
                {
                    if (code == 0) return (true, "发送成功");
                    var msg = root.TryGetProperty("msg", out var m) ? m.GetString() : "";
                    return (false, DescribeError(code, msg ?? ""));
                }

                if (root.TryGetProperty("StatusCode", out var scProp) && scProp.TryGetInt32(out var sc))
                {
                    if (sc == 0) return (true, "发送成功");
                    return (false, DescribeError(sc, ""));
                }
            }
            catch { /* body 非 JSON，按 HTTP 状态判断 */ }

            return (resp.IsSuccessStatusCode, "已发送（未确认）");
        }
        catch (Exception ex)
        {
            // 推送失败静默处理，不打断主流程
            return (false, ex.Message);
        }
    }

    /// <summary>飞书自定义机器人签名：sign = base64(HMAC-SHA256(key = timestamp\nsecret, msg = 空))</summary>
    private static string Sign(string timestamp, string secret)
    {
        var stringToSign = timestamp + "\n" + secret;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(stringToSign));
        var hash = hmac.ComputeHash(Array.Empty<byte>());
        return Convert.ToBase64String(hash);
    }

    private static string DescribeError(int code, string msg)
    {
        var hint = code switch
        {
            19001 => "Webhook token 无效（机器人可能已被移除）",
            19021 => "签名校验失败：机器人开启了“签名校验”，请检查签名密钥是否正确",
            _ => ""
        };
        return $"飞书错误码 {code}：{msg} {hint}".Trim();
    }
}