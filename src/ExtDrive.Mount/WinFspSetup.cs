using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace ExtDrive.Mount;

/// <summary>Finds the WinFsp installation and installs WinFsp from its official GitHub release when missing.</summary>
public static class WinFspSetup
{
    private const string RegistryKey = @"SOFTWARE\WOW6432Node\WinFsp";
    private const string LatestReleaseApi = "https://api.github.com/repos/winfsp/winfsp/releases/latest";

    /// <summary>Installation folder of WinFsp, or null if it is not installed.</summary>
    public static string? InstallDirectory
    {
        get
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(RegistryKey);
                return key?.GetValue("InstallDir") as string;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                return null;
            }
        }
    }

    private static string? DllPath
    {
        get
        {
            string? dir = InstallDirectory;
            if (dir is null) return null;
            string arch = RuntimeInformationArch();
            string path = Path.Combine(dir, "bin", $"winfsp-{arch}.dll");
            return File.Exists(path) ? path : null;
        }
    }

    private static string RuntimeInformationArch() =>
        System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
        {
            System.Runtime.InteropServices.Architecture.Arm64 => "a64",
            System.Runtime.InteropServices.Architecture.X86 => "x86",
            _ => "x64",
        };

    public static bool IsInstalled => DllPath is not null;

    /// <summary>Version of the installed driver DLL, e.g. "2.2.26xxx".</summary>
    public static string? InstalledVersion
    {
        get
        {
            string? dll = DllPath;
            return dll is null ? null : FileVersionInfo.GetVersionInfo(dll).FileVersion;
        }
    }

    /// <summary>
    /// Downloads the WinFsp MSI of the latest release (checking the SHA-256 published by GitHub) and runs it
    /// with elevation. Returns true if WinFsp is installed afterwards.
    /// </summary>
    public static async Task<bool> DownloadAndInstallAsync(HttpClient http, IProgress<double>? progress, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (request.Headers.UserAgent.Count == 0) request.Headers.UserAgent.ParseAdd("ExtDrive");
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var release = await response.Content.ReadFromJsonAsync<Release>(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Empty answer from GitHub.");
        var asset = release.Assets.FirstOrDefault(a => a.Name.StartsWith("winfsp-", StringComparison.OrdinalIgnoreCase)
                && a.Name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("The WinFsp release has no MSI file.");

        string file = Path.Combine(Path.GetTempPath(), asset.Name);
        using (var download = await http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            download.EnsureSuccessStatusCode();
            long total = download.Content.Headers.ContentLength ?? asset.Size;
            await using var source = await download.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var target = File.Create(file);
            var buffer = new byte[81920];
            long done = 0;
            int n;
            while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
                if (total > 0) progress?.Report((double)done / total);
            }
        }

        if (asset.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            await using var stream = File.OpenRead(file);
            string actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
            if (!string.Equals(actual, digest[7..], StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(file);
                throw new InvalidOperationException("The downloaded WinFsp installer is damaged (SHA-256 mismatch).");
            }
        }

        var psi = new ProcessStartInfo("msiexec.exe", $"/i \"{file}\" /passive /norestart")
        {
            UseShellExecute = true,
            Verb = "runas",
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("msiexec did not start.");
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        try { File.Delete(file); } catch (IOException) { }
        return IsInstalled;
    }

    private sealed record Release([property: JsonPropertyName("tag_name")] string Tag, [property: JsonPropertyName("assets")] List<Asset> Assets);

    private sealed record Asset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("size")] long Size,
        [property: JsonPropertyName("browser_download_url")] string DownloadUrl,
        [property: JsonPropertyName("digest")] string? Digest);
}
