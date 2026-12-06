using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using NetworkDiscoveryTool.Server.Data;
using NetworkDiscoveryTool.Server.Models;

namespace NetworkDiscoveryTool.Server.Services;

public sealed record TokenClaims(int UserId, string Username, string Role, long ExpiresUnix);

public sealed class AuthTokenService
{
    private readonly byte[] _signingKey;

    public AuthTokenService(IConfiguration config)
    {
        var configuredKey = config["Auth:SigningKey"]
                            ?? Environment.GetEnvironmentVariable("AUTH_SIGNING_KEY");

        if (!string.IsNullOrWhiteSpace(configuredKey) && configuredKey.Length >= 32)
        {
            _signingKey = SHA256.HashData(Encoding.UTF8.GetBytes(configuredKey));
        }
        else
        {
            _signingKey = RandomNumberGenerator.GetBytes(32);
            Console.WriteLine("[Auth SECURITY] Auth:SigningKey not configured (min 32 chars). Generated ephemeral per-process signing key; set Auth:SigningKey or AUTH_SIGNING_KEY in production.");
        }
    }

    public string IssueToken(ServerUser user, TimeSpan? lifetime = null)
    {
        var ttl = lifetime ?? (string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase)
            ? TimeSpan.FromHours(12)
            : TimeSpan.FromDays(7));

        var headerJson = "{\"alg\":\"HS256\",\"typ\":\"JWT\"}";
        var payloadObj = new
        {
            uid = user.Id,
            usr = user.Username,
            role = user.Role,
            exp = DateTimeOffset.UtcNow.Add(ttl).ToUnixTimeSeconds()
        };
        var payloadJson = JsonSerializer.Serialize(payloadObj);

        var headerB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(headerJson));
        var payloadB64 = Base64UrlEncode(Encoding.UTF8.GetBytes(payloadJson));
        var signingInput = $"{headerB64}.{payloadB64}";

        using var hmac = new HMACSHA256(_signingKey);
        var sig = hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput));
        var sigB64 = Base64UrlEncode(sig);

        return $"{signingInput}.{sigB64}";
    }

    public bool TryValidateToken(string? token, out TokenClaims? claims)
    {
        claims = null;
        if (string.IsNullOrWhiteSpace(token)) return false;

        var parts = token.Split('.');
        if (parts.Length != 3) return false;

        try
        {
            var signingInput = $"{parts[0]}.{parts[1]}";
            using var hmac = new HMACSHA256(_signingKey);
            var expectedSig = hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput));
            var providedSig = Base64UrlDecode(parts[2]);

            if (providedSig.Length != expectedSig.Length ||
                !CryptographicOperations.FixedTimeEquals(providedSig, expectedSig))
            {
                return false;
            }

            var payloadBytes = Base64UrlDecode(parts[1]);
            using var doc = JsonDocument.Parse(payloadBytes);
            var root = doc.RootElement;

            if (!root.TryGetProperty("uid", out var uidEl) || !uidEl.TryGetInt32(out int uid)) return false;
            if (!root.TryGetProperty("usr", out var usrEl) || usrEl.ValueKind != JsonValueKind.String) return false;
            if (!root.TryGetProperty("role", out var roleEl) || roleEl.ValueKind != JsonValueKind.String) return false;
            if (!root.TryGetProperty("exp", out var expEl) || !expEl.TryGetInt64(out long exp)) return false;

            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= exp)
                return false;

            claims = new TokenClaims(uid, usrEl.GetString() ?? "", roleEl.GetString() ?? "User", exp);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public bool TryValidateRequest(HttpRequest request, out TokenClaims? claims)
    {
        claims = null;
        var authHeader = request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(authHeader) ||
            !authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var token = authHeader["Bearer ".Length..].Trim();
        return TryValidateToken(token, out claims);
    }

    public async Task<ServerUser?> RequireAdminAsync(HttpContext http, ServerDbContext db)
    {
        if (!TryValidateRequest(http.Request, out var claims) || claims == null)
            return null;

        if (!string.Equals(claims.Role, "Admin", StringComparison.OrdinalIgnoreCase))
            return null;

        var user = await db.Users.FindAsync(claims.UserId);
        if (user == null ||
            !string.Equals(user.Role, "Admin", StringComparison.OrdinalIgnoreCase) ||
            user.Status == nameof(UserSubscriptionStatus.Suspended))
        {
            return null;
        }

        return user;
    }

    public async Task<ServerUser?> RequireAuthenticatedUserAsync(HttpContext http, ServerDbContext db)
    {
        if (!TryValidateRequest(http.Request, out var claims) || claims == null)
            return null;

        var user = await db.Users.FindAsync(claims.UserId);
        if (user == null || user.Status == nameof(UserSubscriptionStatus.Suspended))
            return null;

        return user;
    }

    private static string Base64UrlEncode(byte[] input)
    {
        return Convert.ToBase64String(input)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static byte[] Base64UrlDecode(string input)
    {
        var s = input.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }
}
