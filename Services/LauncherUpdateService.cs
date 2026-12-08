using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using YSLauncher.Platforms.Linux;

namespace YSLauncher.Services;

public class LauncherUpdateInfo
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "";
    [JsonPropertyName("message")]
    public string? Message { get; set; }
    [JsonPropertyName("download_win")]
    public string? DownloadWin { get; set; }
    [JsonPropertyName("download_linux")]
    public string? DownloadLinux { get; set; }
    [JsonPropertyName("download_mac")]
    public string? DownloadMac { get; set; }

    public string? GetCurrentPlatformDownloadUrl()
    {
        if (OperatingSystem.IsWindows()) return DownloadWin;
        if (OperatingSystem.IsMacOS()) return DownloadMac;
        if (OperatingSystem.IsLinux()) return DownloadLinux;
        return null;
    }
}

public static class LauncherUpdateService
{
    public const string CurrentLauncherVersion = "1.0.1";
    public const string VersionCheckUrl = "https://raw.githubusercontent.com/rdealoci/YSLauncher/main/version.json";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, StringBuilder? packageFullName);

    public static bool IsStorePackaged()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            int length = 0;
            int result = GetCurrentPackageFullName(ref length, null);
            if (result == 0 || result == 122) return true;
        }
        catch { }

        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && exe.Contains("\\WindowsApps\\", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch { }

        return false;
    }

    private static readonly HttpClient _httpClient = new HttpClient
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    public static async Task<LauncherUpdateInfo?> CheckForLauncherUpdateAsync(CancellationToken cancellationToken = default)
    {
        if (IsStorePackaged()) return null;

        try
        {
            string urlWithBuster = $"{VersionCheckUrl}?_t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            using var req = new HttpRequestMessage(HttpMethod.Get, urlWithBuster);
            req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true, NoStore = true };

            using var res = await _httpClient.SendAsync(req, cancellationToken);
            if (!res.IsSuccessStatusCode) return null;

            string json = await res.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(json)) return null;

            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var info = JsonSerializer.Deserialize<LauncherUpdateInfo>(json, options);
            if (info == null || string.IsNullOrWhiteSpace(info.Version)) return null;

            if (IsNewerVersion(info.Version, CurrentLauncherVersion))
            {
                AppLogger.Log("LauncherUpdate", $"New launcher version found: '{info.Version}' (Current: '{CurrentLauncherVersion}').");
                return info;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Warning("LauncherUpdate", "Failed to check for launcher update.", ex);
        }

        return null;
    }

    public static bool IsNewerVersion(string remoteVersion, string localVersion)
    {
        if (string.IsNullOrWhiteSpace(remoteVersion)) return false;
        if (string.IsNullOrWhiteSpace(localVersion)) return true;

        string cleanRemote = remoteVersion.Trim().TrimStart('v', 'V');
        string cleanLocal = localVersion.Trim().TrimStart('v', 'V');

        if (Version.TryParse(cleanRemote, out var rVer) && Version.TryParse(cleanLocal, out var lVer))
        {
            return rVer > lVer;
        }

        return !string.Equals(cleanRemote, cleanLocal, StringComparison.OrdinalIgnoreCase);
    }

    public static async Task DownloadAndApplyUpdateAsync(string downloadUrl, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        if (IsStorePackaged()) return;

        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(currentExe) || !File.Exists(currentExe))
        {
            currentExe = Process.GetCurrentProcess().MainModule?.FileName;
        }

        if (string.IsNullOrEmpty(currentExe) || !File.Exists(currentExe))
        {
            throw new InvalidOperationException("Could not determine current launcher executable path.");
        }

        string tempDownloadPath = Path.Combine(Path.GetTempPath(), $"YSLauncher_update_{Guid.NewGuid():N}.tmp");

        try
        {
            using (var response = await _httpClient.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();

                long totalBytes = response.Content.Headers.ContentLength ?? -1;
                long totalRead = 0;
                byte[] buffer = new byte[65536];

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                using var fs = new FileStream(tempDownloadPath, FileMode.Create, FileAccess.Write, FileShare.None);

                int read;
                int lastPct = -1;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken)) > 0)
                {
                    await fs.WriteAsync(buffer, 0, read, cancellationToken);
                    totalRead += read;
                    if (totalBytes > 0 && progress != null)
                    {
                        int pct = (int)((totalRead * 100) / totalBytes);
                        if (pct != lastPct)
                        {
                            lastPct = pct;
                            progress.Report(pct);
                        }
                    }
                }
            }

            var fi = new FileInfo(tempDownloadPath);
            if (!fi.Exists || fi.Length < 1024 * 100)
            {
                throw new InvalidOperationException("Downloaded launcher update file is corrupted or too small.");
            }

            if (OperatingSystem.IsWindows())
            {
                string dir = Path.GetDirectoryName(currentExe)!;
                string newExePath = Path.Combine(dir, "YSLauncher.new.exe");

                File.Copy(tempDownloadPath, newExePath, overwrite: true);
                try { File.Delete(tempDownloadPath); } catch { }

                string cmdArgs = $"/c ping 127.0.0.1 -n 2 > nul & move /y \"{newExePath}\" \"{currentExe}\" & start \"\" \"{currentExe}\"";
                var psi = new ProcessStartInfo("cmd.exe", cmdArgs)
                {
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WorkingDirectory = dir
                };

                AppLogger.Log("LauncherUpdate", "Restarting into updated Windows launcher...");
                Process.Start(psi);
                Environment.Exit(0);
            }
            else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                EnsureExecutable(tempDownloadPath);

                File.Move(tempDownloadPath, currentExe, overwrite: true);
                EnsureExecutable(currentExe);

                AppLogger.Log("LauncherUpdate", "Restarting into updated Linux/Mac launcher...");
                var psi = new ProcessStartInfo(currentExe)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(currentExe)
                };
                Process.Start(psi);
                Environment.Exit(0);
            }
        }
        catch
        {
            try { if (File.Exists(tempDownloadPath)) File.Delete(tempDownloadPath); } catch { }
            throw;
        }
    }

    private static void EnsureExecutable(string path)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                          UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                          UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch
            {
                try
                {
                    Process.Start(new ProcessStartInfo("chmod", $"+x \"{path}\"") { CreateNoWindow = true, UseShellExecute = false })?.WaitForExit(3000);
                }
                catch { }
            }
        }
    }
}
