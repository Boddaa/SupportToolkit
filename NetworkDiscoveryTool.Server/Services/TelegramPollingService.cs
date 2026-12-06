using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NetworkDiscoveryTool.Server.Data;
using NetworkDiscoveryTool.Server.Models;

namespace NetworkDiscoveryTool.Server.Services;

public sealed class TelegramPollingService : BackgroundService
{
    private readonly IServiceProvider _services;
    private readonly IConfiguration _config;
    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromSeconds(35) };
    private long _offset = 0;

    public static readonly ConcurrentDictionary<string, bool> ApprovedUsersCache = new(StringComparer.OrdinalIgnoreCase);
    public static readonly ConcurrentDictionary<string, bool> RejectedUsersCache = new(StringComparer.OrdinalIgnoreCase);

    public TelegramPollingService(IServiceProvider services, IConfiguration config)
    {
        _services = services;
        _config = config;
    }

    private string ConfiguredAdminChatId =>
        (_config["Telegram:AdminChatId"] ?? Environment.GetEnvironmentVariable("TELEGRAM_ADMIN_CHAT_ID") ?? string.Empty).Trim();

    private bool IsAuthorizedAdminPeer(JsonElement container, bool isCallback)
    {
        var expectedAdminId = ConfiguredAdminChatId;
        if (string.IsNullOrWhiteSpace(expectedAdminId))
            return false;

        string? fromId = null;
        if (container.TryGetProperty("from", out var fromEl) && fromEl.TryGetProperty("id", out var fid))
        {
            fromId = fid.ValueKind == JsonValueKind.Number ? fid.GetInt64().ToString() : fid.GetString();
        }

        string? chatId = null;
        if (isCallback)
        {
            if (container.TryGetProperty("message", out var msgEl) &&
                msgEl.TryGetProperty("chat", out var chatEl) &&
                chatEl.TryGetProperty("id", out var cid))
            {
                chatId = cid.ValueKind == JsonValueKind.Number ? cid.GetInt64().ToString() : cid.GetString();
            }
        }
        else
        {
            if (container.TryGetProperty("chat", out var chatEl) &&
                chatEl.TryGetProperty("id", out var cid))
            {
                chatId = cid.ValueKind == JsonValueKind.Number ? cid.GetInt64().ToString() : cid.GetString();
            }
        }

        return string.Equals(fromId, expectedAdminId, StringComparison.Ordinal) &&
               string.Equals(chatId, expectedAdminId, StringComparison.Ordinal);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var token = _config["Telegram:BotToken"]
                    ?? Environment.GetEnvironmentVariable("TELEGRAM_BOT_TOKEN");
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(ConfiguredAdminChatId))
        {
            Console.WriteLine("[TelegramBot] BotToken or AdminChatId not configured. Polling disabled for security.");
            return;
        }

        // Delete any existing webhook so Telegram routes all updates to getUpdates polling immediately
        try
        {
            await HttpClient.GetAsync($"https://api.telegram.org/bot{token}/deleteWebhook?drop_pending_updates=false", stoppingToken);
            Console.WriteLine("[TelegramBot] Polling service active. Webhook cleared.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[TelegramBot] Failed to clear webhook: {ex.Message}");
        }

        // Wait 2 seconds for server startup to complete
        await Task.Delay(2000, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var url = $"https://api.telegram.org/bot{token}/getUpdates?offset={_offset}&timeout=20";
                var response = await HttpClient.GetAsync(url, stoppingToken);

                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync(stoppingToken);
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;

                    if (root.TryGetProperty("result", out var results) && results.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var update in results.EnumerateArray())
                        {
                            if (update.TryGetProperty("update_id", out var uid))
                            {
                                _offset = uid.GetInt64() + 1;
                            }

                            if (update.TryGetProperty("callback_query", out var cb))
                            {
                                await HandleCallbackQueryAsync(cb);
                            }
                            else if (update.TryGetProperty("message", out var msg))
                            {
                                await HandleTextMessageAsync(msg);
                            }
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Telegram Polling Error] {ex.Message}");
                await Task.Delay(3000, stoppingToken);
            }
        }
    }

    private async Task HandleCallbackQueryAsync(JsonElement cb)
    {
        var queryId = cb.TryGetProperty("id", out var qid) && qid.ValueKind == JsonValueKind.String ? qid.GetString() ?? "" : "";
        var data = cb.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";

        // SECURITY: Strictly verify BOTH sender (from.id) and chat (message.chat.id) match AdminChatId
        if (!IsAuthorizedAdminPeer(cb, isCallback: true))
        {
            Console.WriteLine("[TelegramBot SECURITY] Rejected unauthorized callback_query from non-admin peer.");
            if (!string.IsNullOrWhiteSpace(queryId))
            {
                try
                {
                    using var rejectScope = _services.CreateScope();
                    var tg = rejectScope.ServiceProvider.GetRequiredService<TelegramNotifier>();
                    await tg.AnswerCallbackQueryAsync(queryId, "⛔ Unauthorized.");
                }
                catch { }
            }
            return;
        }

        try
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            var telegram = scope.ServiceProvider.GetRequiredService<TelegramNotifier>();

            // 1a. appr_id:{userId} -> Safe ID-based approve user registration
            if (data.StartsWith("appr_id:", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(data["appr_id:".Length..], out int targetUserId))
                {
                    var user = await db.Users.FindAsync(targetUserId);
                    if (user != null)
                    {
                        ApprovedUsersCache[user.Username] = true;
                        RejectedUsersCache.TryRemove(user.Username, out _);

                        user.IsApproved = true;
                        var baseDate = (user.SubscriptionExpiresAt.HasValue && user.SubscriptionExpiresAt.Value > DateTime.UtcNow)
                            ? user.SubscriptionExpiresAt.Value
                            : DateTime.UtcNow;

                        user.SubscriptionExpiresAt = baseDate.AddMonths(1);
                        user.Status = nameof(UserSubscriptionStatus.Subscribed);

                        var boundHwids = await db.UserDevices.Where(ud => ud.UserId == user.Id).Select(ud => ud.HardwareId).ToListAsync();
                        foreach (var hw in boundHwids)
                        {
                            var dev = await db.Devices.FirstOrDefaultAsync(dev => dev.HardwareId == hw);
                            if (dev != null) { dev.IsBlocked = false; dev.BlockReason = null; }
                        }
                        if (!string.IsNullOrWhiteSpace(user.LastLoginHwid))
                        {
                            var origDev = await db.Devices.FirstOrDefaultAsync(dev => dev.HardwareId == user.LastLoginHwid);
                            if (origDev != null) { origDev.IsBlocked = false; origDev.BlockReason = null; }
                        }

                        await db.SaveChangesAsync();
                        await telegram.AnswerCallbackQueryAsync(queryId, $"✅ {user.Username} APPROVED!");
                        await telegram.SendApprovalNotificationAsync(user.Username, "Approved (1 Month Subscribed)");
                        return;
                    }
                }
            }

            // 1b. appr:{username}:{shortHwid} -> Legacy approve user registration
            if (data.StartsWith("appr:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = data.Split(':');
                if (parts.Length >= 2)
                {
                    var targetUsername = parts[1].Trim();
                    ApprovedUsersCache[targetUsername] = true;
                    RejectedUsersCache.TryRemove(targetUsername, out _);

                    var user = await db.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == targetUsername.ToLower());
                    if (user != null)
                    {
                        user.IsApproved = true;
                        var baseDate = (user.SubscriptionExpiresAt.HasValue && user.SubscriptionExpiresAt.Value > DateTime.UtcNow)
                            ? user.SubscriptionExpiresAt.Value
                            : DateTime.UtcNow;

                        user.SubscriptionExpiresAt = baseDate.AddMonths(1);
                        user.Status = nameof(UserSubscriptionStatus.Subscribed);

                        // Unblock devices
                        var boundHwids = await db.UserDevices.Where(ud => ud.UserId == user.Id).Select(ud => ud.HardwareId).ToListAsync();
                        foreach (var hw in boundHwids)
                        {
                            var dev = await db.Devices.FirstOrDefaultAsync(dev => dev.HardwareId == hw);
                            if (dev != null) { dev.IsBlocked = false; dev.BlockReason = null; }
                        }
                        if (!string.IsNullOrWhiteSpace(user.LastLoginHwid))
                        {
                            var origDev = await db.Devices.FirstOrDefaultAsync(dev => dev.HardwareId == user.LastLoginHwid);
                            if (origDev != null) { origDev.IsBlocked = false; origDev.BlockReason = null; }
                        }

                        await db.SaveChangesAsync();
                        await telegram.AnswerCallbackQueryAsync(queryId, $"✅ {user.Username} APPROVED!");
                        await telegram.SendApprovalNotificationAsync(user.Username, "Approved (1 Month Subscribed)");
                        return;
                    }
                    else
                    {
                        await telegram.AnswerCallbackQueryAsync(queryId, $"✅ '{targetUsername}' approval cached!");
                        await telegram.SendApprovalNotificationAsync(targetUsername, "Approval token recorded for workstation");
                        return;
                    }
                }
            }

            // 2. rejc:{username}:{shortHwid} -> Reject user registration
            if (data.StartsWith("rejc:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = data.Split(':');
                if (parts.Length >= 2)
                {
                    var targetUsername = parts[1].Trim();
                    RejectedUsersCache[targetUsername] = true;
                    ApprovedUsersCache.TryRemove(targetUsername, out _);

                    var user = await db.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == targetUsername.ToLower());
                    if (user != null)
                    {
                        user.IsApproved = false;
                        user.Status = nameof(UserSubscriptionStatus.Suspended);
                        await db.SaveChangesAsync();
                    }

                    await telegram.AnswerCallbackQueryAsync(queryId, $"❌ '{targetUsername}' REJECTED.");
                    await telegram.SendRejectionNotificationAsync(targetUsername);
                    return;
                }
            }

            // 3. sub:{months}:{userId} -> Extend/Activate subscription (bounded 1..36 months)
            if (data.StartsWith("sub:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = data.Split(':');
                if (parts.Length >= 3 && int.TryParse(parts[1], out int months) && months >= 1 && months <= 36 && int.TryParse(parts[2], out int userId))
                {
                    var user = await db.Users.FindAsync(userId);
                    if (user != null)
                    {
                        var baseDate = (user.SubscriptionExpiresAt.HasValue && user.SubscriptionExpiresAt.Value > DateTime.UtcNow)
                            ? user.SubscriptionExpiresAt.Value
                            : DateTime.UtcNow;

                        user.SubscriptionExpiresAt = baseDate.AddMonths(months);
                        user.Status = nameof(UserSubscriptionStatus.Subscribed);
                        user.IsApproved = true;

                        ApprovedUsersCache[user.Username] = true;
                        RejectedUsersCache.TryRemove(user.Username, out _);

                        // Unblock all devices bound to this user
                        var boundHwids = await db.UserDevices.Where(ud => ud.UserId == user.Id).Select(ud => ud.HardwareId).ToListAsync();
                        foreach (var hw in boundHwids)
                        {
                            var dev = await db.Devices.FirstOrDefaultAsync(d => d.HardwareId == hw);
                            if (dev != null)
                            {
                                dev.IsBlocked = false;
                                dev.BlockReason = null;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(user.LastLoginHwid))
                        {
                            var origDev = await db.Devices.FirstOrDefaultAsync(d => d.HardwareId == user.LastLoginHwid);
                            if (origDev != null)
                            {
                                origDev.IsBlocked = false;
                                origDev.BlockReason = null;
                            }
                        }

                        await db.SaveChangesAsync();

                        await telegram.AnswerCallbackQueryAsync(queryId, $"✅ {user.Username} activated for {months} Month(s)!");
                        await telegram.SendSubscriptionExtendedAlertAsync(user.Username, months, user.SubscriptionExpiresAt.Value);
                        return;
                    }
                }
            }

            // 4. ext:{days}:{userId} -> Extend 24h trial (bounded 1..365 days)
            if (data.StartsWith("ext:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = data.Split(':');
                if (parts.Length >= 3 && int.TryParse(parts[1], out int days) && days >= 1 && days <= 365 && int.TryParse(parts[2], out int userId))
                {
                    var user = await db.Users.FindAsync(userId);
                    if (user != null)
                    {
                        var baseDate = (user.TrialExpiresAt.HasValue && user.TrialExpiresAt.Value > DateTime.UtcNow)
                            ? user.TrialExpiresAt.Value
                            : DateTime.UtcNow;

                        user.TrialExpiresAt = baseDate.AddDays(days);
                        user.Status = nameof(UserSubscriptionStatus.Trial);
                        user.IsApproved = true;

                        ApprovedUsersCache[user.Username] = true;
                        RejectedUsersCache.TryRemove(user.Username, out _);

                        if (!string.IsNullOrWhiteSpace(user.LastLoginHwid))
                        {
                            var dev = await db.Devices.FirstOrDefaultAsync(d => d.HardwareId == user.LastLoginHwid);
                            if (dev != null)
                            {
                                dev.TrialExpiresAt = user.TrialExpiresAt.Value;
                                dev.IsTrialConsumed = false;
                                dev.IsBlocked = false;
                            }
                        }

                        await db.SaveChangesAsync();
                        await telegram.AnswerCallbackQueryAsync(queryId, $"⏳ Trial extended +{days} Day for {user.Username}!");
                        return;
                    }
                }
            }

            // 5. blk:{shortHwid} -> Block device (require >= 8 chars and unambiguous match)
            if (data.StartsWith("blk:", StringComparison.OrdinalIgnoreCase))
            {
                var shortHwid = data.Substring(4).Trim();
                if (shortHwid.Length >= 8)
                {
                    var matchingDevices = await db.Devices.Where(d => d.HardwareId.StartsWith(shortHwid)).Take(2).ToListAsync();
                    if (matchingDevices.Count == 1)
                    {
                        var device = matchingDevices[0];
                        device.IsBlocked = true;
                        device.BlockReason = "Blocked remotely via Telegram";
                        await db.SaveChangesAsync();
                        await telegram.AnswerCallbackQueryAsync(queryId, $"🚫 Device {device.HardwareId[..Math.Min(12, device.HardwareId.Length)]} BLOCKED!");
                        return;
                    }
                }
            }

            // Default acknowledgement to avoid endless button loading spinner
            if (!string.IsNullOrWhiteSpace(queryId))
            {
                await telegram.AnswerCallbackQueryAsync(queryId, "Action acknowledged.");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Telegram Callback Handling Error] {ex.Message}");
            if (!string.IsNullOrWhiteSpace(queryId))
            {
                try
                {
                    using var scope = _services.CreateScope();
                    var telegram = scope.ServiceProvider.GetRequiredService<TelegramNotifier>();
                    await telegram.AnswerCallbackQueryAsync(queryId, "Error processing action.");
                }
                catch { }
            }
        }
    }

    private async Task HandleTextMessageAsync(JsonElement msg)
    {
        // SECURITY: Strictly verify BOTH sender (from.id) and chat (chat.id) match AdminChatId
        if (!IsAuthorizedAdminPeer(msg, isCallback: false))
        {
            Console.WriteLine("[TelegramBot SECURITY] Rejected unauthorized text message from non-admin peer.");
            return;
        }

        try
        {
            var text = msg.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(text)) return;

            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ServerDbContext>();
            var telegram = scope.ServiceProvider.GetRequiredService<TelegramNotifier>();

            // /approve {username}
            if (text.StartsWith("/approve", StringComparison.OrdinalIgnoreCase) || text.StartsWith("approve", StringComparison.OrdinalIgnoreCase))
            {
                var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    var username = parts[1].Trim().TrimStart('@');
                    ApprovedUsersCache[username] = true;
                    RejectedUsersCache.TryRemove(username, out _);

                    var user = await db.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == username.ToLower());
                    if (user != null)
                    {
                        user.IsApproved = true;
                        var baseDate = (user.SubscriptionExpiresAt.HasValue && user.SubscriptionExpiresAt.Value > DateTime.UtcNow)
                            ? user.SubscriptionExpiresAt.Value
                            : DateTime.UtcNow;
                        user.SubscriptionExpiresAt = baseDate.AddMonths(1);
                        user.Status = nameof(UserSubscriptionStatus.Subscribed);
                        await db.SaveChangesAsync();
                        await telegram.SendApprovalNotificationAsync(user.Username, "Approved (1 Month Subscribed via Chat Command)");
                    }
                    else
                    {
                        await telegram.SendApprovalNotificationAsync(username, "Approval cached for workstation");
                    }
                }
            }
            // /reject {username}
            else if (text.StartsWith("/reject", StringComparison.OrdinalIgnoreCase) || text.StartsWith("reject", StringComparison.OrdinalIgnoreCase))
            {
                var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    var username = parts[1].Trim().TrimStart('@');
                    RejectedUsersCache[username] = true;
                    ApprovedUsersCache.TryRemove(username, out _);

                    var user = await db.Users.FirstOrDefaultAsync(u => u.Username.ToLower() == username.ToLower());
                    if (user != null)
                    {
                        user.IsApproved = false;
                        user.Status = nameof(UserSubscriptionStatus.Suspended);
                        await db.SaveChangesAsync();
                    }
                    await telegram.SendRejectionNotificationAsync(username);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Telegram Text Message Error] {ex.Message}");
        }
    }
}
