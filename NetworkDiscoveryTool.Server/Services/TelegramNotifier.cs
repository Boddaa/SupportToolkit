using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace NetworkDiscoveryTool.Server.Services;

public sealed class TelegramNotifier
{
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly IConfiguration _config;

    public TelegramNotifier(IConfiguration config)
    {
        _config = config;
    }

    // Secrets MUST come from configuration or environment variables — never hardcoded!
    public string BotToken => _config["Telegram:BotToken"]
                              ?? Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN")
                              ?? string.Empty;

    public string AdminChatId => _config["Telegram:AdminChatId"]
                                 ?? Environment.GetEnvironmentVariable("TELEGRAM_ADMIN_CHAT_ID")
                                 ?? string.Empty;

    private static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string SafeCallbackPart(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return value.Replace(":", "").Replace("\r", "").Replace("\n", "").Trim();
    }

    public async Task<bool> SendTrialRegistrationAlertAsync(int userId, string username, string email, string hwid, string pcName)
    {
        if (string.IsNullOrWhiteSpace(BotToken) || string.IsNullOrWhiteSpace(AdminChatId))
            return false;

        try
        {
            var safeHwid = SafeCallbackPart(hwid);
            var shortHwid = safeHwid.Length > 16 ? safeHwid[..16] : safeHwid;
            var text =
                $"<b>🚀 NEW USER &amp; TRIAL ACTIVATION</b>\n\n" +
                $"<b>👤 Username:</b> <code>{E(username)}</code> (ID: {userId})\n" +
                $"<b>📧 Email:</b> {E(email)}\n" +
                $"<b>💻 Computer:</b> {E(pcName)}\n" +
                $"<b>🔑 HWID:</b> <code>{E(hwid)}</code>\n" +
                $"<b>📅 Started:</b> {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC\n\n" +
                $"<i>👇 Quick Admin Actions:</i>";

            var url = $"https://api.telegram.org/bot{BotToken}/sendMessage";

            var payload = new
            {
                chat_id = AdminChatId,
                text = text,
                parse_mode = "HTML",
                reply_markup = new
                {
                    inline_keyboard = new[]
                    {
                        new[]
                        {
                            new { text = "✅ Approve Operator", callback_data = $"appr_id:{userId}" },
                            new { text = "⭐ 1 Month", callback_data = $"sub:1:{userId}" }
                        },
                        new[]
                        {
                            new { text = "⏳ +24h Trial", callback_data = $"ext:1:{userId}" },
                            new { text = "🚫 Block Device", callback_data = $"blk:{shortHwid}" }
                        }
                    }
                }
            };

            var json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await HttpClient.PostAsync(url, content);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Telegram Error] {ex.Message}");
            return false;
        }
    }

    public async Task<bool> SendSubscriptionExtendedAlertAsync(string username, int months, DateTime newExpiry)
    {
        if (string.IsNullOrWhiteSpace(BotToken) || string.IsNullOrWhiteSpace(AdminChatId))
            return false;

        try
        {
            var text =
                $"<b>✅ SUBSCRIPTION ACTIVATED</b>\n\n" +
                $"<b>👤 User:</b> <code>{E(username)}</code>\n" +
                $"<b>📅 Duration:</b> +{months} Month(s)\n" +
                $"<b>⏳ New Expiry:</b> {newExpiry:yyyy-MM-dd HH:mm:ss} UTC";

            var url = $"https://api.telegram.org/bot{BotToken}/sendMessage";
            var payload = new { chat_id = AdminChatId, text = text, parse_mode = "HTML" };
            var json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await HttpClient.PostAsync(url, content);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> SendApprovalNotificationAsync(string username, string statusDetails)
    {
        if (string.IsNullOrWhiteSpace(BotToken) || string.IsNullOrWhiteSpace(AdminChatId))
            return false;

        try
        {
            var text =
                $"<b>✅ OPERATOR APPROVED &amp; ACTIVATED</b>\n\n" +
                $"<b>👤 User:</b> <code>{E(username)}</code>\n" +
                $"<b>📋 Status:</b> {E(statusDetails)}\n" +
                $"<b>📅 Approved:</b> {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC";

            var url = $"https://api.telegram.org/bot{BotToken}/sendMessage";
            var payload = new { chat_id = AdminChatId, text = text, parse_mode = "HTML" };
            var json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await HttpClient.PostAsync(url, content);
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<bool> SendRejectionNotificationAsync(string username)
    {
        if (string.IsNullOrWhiteSpace(BotToken) || string.IsNullOrWhiteSpace(AdminChatId))
            return false;

        try
        {
            var text =
                $"<b>❌ OPERATOR REJECTED</b>\n\n" +
                $"<b>👤 User:</b> <code>{E(username)}</code>\n" +
                $"<b>📅 Time:</b> {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC";

            var url = $"https://api.telegram.org/bot{BotToken}/sendMessage";
            var payload = new { chat_id = AdminChatId, text = text, parse_mode = "HTML" };
            var json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await HttpClient.PostAsync(url, content);
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<bool> AnswerCallbackQueryAsync(string callbackQueryId, string text)
    {
        if (string.IsNullOrWhiteSpace(BotToken))
            return false;

        try
        {
            var url = $"https://api.telegram.org/bot{BotToken}/answerCallbackQuery";
            var payload = new { callback_query_id = callbackQueryId, text = text, show_alert = true };
            var json = JsonSerializer.Serialize(payload);
            using var content = new StringContent(json, Encoding.UTF8, "application/json");
            var response = await HttpClient.PostAsync(url, content);
            return response.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}

