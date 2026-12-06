using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;

namespace NetworkDiscoveryTool.Services.Services;

public sealed class AppUpdateService
{
    public const string CurrentVersion = "2.5.0";

    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromMinutes(5) };

    public sealed record UpdateCheckResult(
        bool HasUpdate,
        string LatestVersion,
        string CurrentVersion,
        string DownloadUrl,
        string ReleaseNotes,
        bool IsMandatory,
        long FileSize,
        string PublishedAt,
        string? FileHash = null
    );

    public async Task<UpdateCheckResult?> CheckForUpdateAsync(string serverBaseUrl)
    {
        try
        {
            var cleanUrl = serverBaseUrl.TrimEnd('/');
            var url = $"{cleanUrl}/api/app/check-update?currentVersion={CurrentVersion}";

            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
            var response = await HttpClient.GetAsync(url, cts.Token).ConfigureAwait(false);

            if (response.IsSuccessStatusCode)
            {
                var doc = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: cts.Token).ConfigureAwait(false);
                var rawDownloadUrl = doc.TryGetProperty("downloadUrl", out var du) && du.ValueKind == JsonValueKind.String ? du.GetString() ?? "" : "";
                var resolvedDownloadUrl = rawDownloadUrl;
                if (!string.IsNullOrWhiteSpace(rawDownloadUrl) && rawDownloadUrl.StartsWith("/", StringComparison.Ordinal))
                {
                    resolvedDownloadUrl = $"{cleanUrl}{rawDownloadUrl}";
                }

                return new UpdateCheckResult(
                    HasUpdate: doc.TryGetProperty("hasUpdate", out var hu) && hu.ValueKind == JsonValueKind.True,
                    LatestVersion: doc.TryGetProperty("latestVersion", out var lv) && lv.ValueKind == JsonValueKind.String ? lv.GetString() ?? CurrentVersion : CurrentVersion,
                    CurrentVersion: CurrentVersion,
                    DownloadUrl: resolvedDownloadUrl,
                    ReleaseNotes: doc.TryGetProperty("releaseNotes", out var rn) && rn.ValueKind == JsonValueKind.String ? rn.GetString() ?? "" : "",
                    IsMandatory: doc.TryGetProperty("isMandatory", out var im) && im.ValueKind == JsonValueKind.True,
                    FileSize: doc.TryGetProperty("fileSize", out var fs) && fs.ValueKind == JsonValueKind.Number && fs.TryGetInt64(out var s) ? s : 0,
                    PublishedAt: doc.TryGetProperty("publishedAt", out var pa) && pa.ValueKind == JsonValueKind.String ? pa.GetString() ?? "" : "",
                    FileHash: doc.TryGetProperty("fileHash", out var fh) && fh.ValueKind == JsonValueKind.String ? fh.GetString() : null
                );
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Failed to check for updates: {ex.Message}");
        }

        return null;
    }

    public async Task DownloadAndApplyUpdateAsync(
        string downloadUrl,
        IProgress<double>? progress = null,
        string? expectedSha256 = null,
        string? trustedServerBaseUrl = null)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
        {
            throw new InvalidOperationException("Could not determine current executable path.");
        }

        // SECURITY 1: Validate download URL scheme & origin
        if (!Uri.TryCreate(downloadUrl, UriKind.Absolute, out var downloadUri) ||
            (downloadUri.Scheme != Uri.UriSchemeHttps && downloadUri.Scheme != Uri.UriSchemeHttp))
        {
            throw new InvalidOperationException("Invalid update download URL.");
        }

        if (!string.IsNullOrWhiteSpace(trustedServerBaseUrl) &&
            Uri.TryCreate(trustedServerBaseUrl, UriKind.Absolute, out var trustedUri))
        {
            bool sameHost = string.Equals(downloadUri.Host, trustedUri.Host, StringComparison.OrdinalIgnoreCase);
            if (!sameHost && downloadUri.Scheme != Uri.UriSchemeHttps)
            {
                throw new InvalidOperationException("Untrusted external HTTP update URL rejected.");
            }
        }
        else if (downloadUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("Update downloads require HTTPS.");
        }

        // SECURITY 2: Require SHA-256 hash before applying any elevated executable replacement
        if (string.IsNullOrWhiteSpace(expectedSha256) || expectedSha256.Trim().Length != 64)
        {
            throw new InvalidOperationException("Update rejected: missing valid SHA-256 integrity hash from server.");
        }

        byte[] expectedHashBytes;
        try
        {
            expectedHashBytes = Convert.FromHexString(expectedSha256.Trim());
        }
        catch
        {
            throw new InvalidOperationException("Update rejected: malformed SHA-256 hash.");
        }

        var tempDir = Path.GetTempPath();
        var tempNewExe = Path.Combine(tempDir, $"SupportToolKit_update_{Guid.NewGuid():N}.exe");

        try
        {
            // 1. Download file with progress tracking
            using (var response = await HttpClient.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                await using var contentStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var fileStream = new FileStream(tempNewExe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);

                var buffer = new byte[81920];
                long totalRead = 0;
                int bytesRead;

                while ((bytesRead = await contentStream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead)).ConfigureAwait(false);
                    totalRead += bytesRead;

                    if (totalBytes > 0 && progress != null)
                    {
                        progress.Report((double)totalRead / totalBytes * 100.0);
                    }
                }
            }

            // 2. Verify file size, PE MZ magic header, and SHA-256 cryptographic integrity
            var downloadedInfo = new FileInfo(tempNewExe);
            if (!downloadedInfo.Exists || downloadedInfo.Length < 100_000)
            {
                throw new InvalidOperationException("Downloaded file appears corrupt or incomplete.");
            }

            await using (var verifyStream = File.OpenRead(tempNewExe))
            {
                byte[] magic = new byte[2];
                if (await verifyStream.ReadAsync(magic.AsMemory(0, 2)).ConfigureAwait(false) < 2 || magic[0] != 0x4D || magic[1] != 0x5A)
                {
                    throw new InvalidOperationException("Update rejected: downloaded file is not a valid Windows executable.");
                }

                verifyStream.Position = 0;
                byte[] actualHashBytes = await SHA256.HashDataAsync(verifyStream).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(actualHashBytes, expectedHashBytes))
                {
                    throw new InvalidOperationException("Update rejected: SHA-256 checksum verification failed!");
                }
            }
        }
        catch
        {
            try { if (File.Exists(tempNewExe)) File.Delete(tempNewExe); } catch { }
            throw;
        }

        // 3. Generate and trigger silent replacement script
        var currentPid = Environment.ProcessId;
        var updaterScript = Path.Combine(tempDir, $"stk_updater_{Guid.NewGuid():N}.bat");

        var scriptContent = $@"@echo off
set OLD_PID={currentPid}
set TARGET=""{currentExe}""
set NEW=""{tempNewExe}""

:: 1. Wait for parent process to exit
:loop
tasklist /fi ""pid eq %OLD_PID%"" 2>nul | find ""%OLD_PID%"" >nul
if not errorlevel 1 (
    timeout /t 1 /nobreak >nul
    goto loop
)

:: 2. Overwrite target executable
timeout /t 1 /nobreak >nul
copy /y %NEW% %TARGET% >nul
if errorlevel 1 (
    timeout /t 2 /nobreak >nul
    copy /y %NEW% %TARGET% >nul
)

:: 3. Delete downloaded temporary file
del /f /q %NEW% >nul 2>nul

:: 4. Relaunch updated application
start """" %TARGET%

:: 5. Self delete this updater script
(goto) 2>nul & del ""%~f0""
";

        await File.WriteAllTextAsync(updaterScript, scriptContent).ConfigureAwait(false);

        // 4. Launch the updater script in detached hidden mode
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{updaterScript}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        Process.Start(startInfo);

        // 5. Clean exit
        System.Diagnostics.Debug.WriteLine("Update launched successfully. Exiting application to apply update.");
        await Task.Delay(200).ConfigureAwait(false);
        Environment.Exit(0);
    }
}
