using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Wwe2k16Launcher;

internal sealed record ReleaseInfo(string Version, string Name, string Notes, Uri Asset, string? Sha256);

internal static class AppUpdater
{
    const string Api = "https://api.github.com/repos/iMrBurn/wwe2k16-pc/releases/latest";
    static readonly HttpClient Http = CreateClient();
    public static string CurrentVersion => typeof(AppUpdater).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";

    static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("WWE2K16Launcher", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static async Task<ReleaseInfo?> CheckAsync()
    {
        using var response = await Http.GetAsync(Api);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return null;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        var version = tag.TrimStart('v', 'V');
        if (!Version.TryParse(version, out var latest) || !Version.TryParse(CurrentVersion, out var current))
            throw new InvalidDataException("Release version must use a numeric tag such as v3.1.0.");
        if (latest <= current) return null;
        var assets = root.GetProperty("assets").EnumerateArray();
        foreach (var asset in assets)
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;
            return new ReleaseInfo(version,
                root.TryGetProperty("name", out var releaseName) ? releaseName.GetString() ?? tag : tag,
                root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "",
                new Uri(asset.GetProperty("browser_download_url").GetString()!),
                asset.TryGetProperty("digest", out var digest) ? digest.GetString()?.Replace("sha256:", "", StringComparison.OrdinalIgnoreCase) : null);
        }
        throw new InvalidDataException("The latest GitHub release has no ZIP asset.");
    }

    public static async Task DownloadAndInstallAsync(Form owner, ReleaseInfo release)
    {
        using var response = await Http.GetAsync(release.Asset, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        string staging = Path.Combine(Path.GetTempPath(), "WWE2K16-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        string zip = Path.Combine(staging, "release.zip");
        await using (var output = File.Create(zip)) await response.Content.CopyToAsync(output);
        if (!string.IsNullOrWhiteSpace(release.Sha256))
        {
            using var stream = File.OpenRead(zip);
            var actual = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(stream));
            if (!actual.Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The downloaded release checksum does not match GitHub's digest.");
        }

        using (var archive = ZipFile.OpenRead(zip))
        {
            foreach (var entry in archive.Entries)
            {
                var rel = entry.FullName.Replace('\\', '/');
                if (rel.StartsWith('/') || rel.Split('/').Any(part => part == ".."))
                    throw new InvalidDataException("The release ZIP contains an unsafe path.");
                if (rel.Equals("WWE 2K16 PC.exe", StringComparison.OrdinalIgnoreCase) || rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase))
                {
                    var dest = Path.GetFullPath(Path.Combine(staging, "payload", rel.Replace('/', Path.DirectorySeparatorChar)));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    if (entry.Length > 0) entry.ExtractToFile(dest, true);
                }
            }
        }
        string payload = Path.Combine(staging, "payload");
        if (!File.Exists(Path.Combine(payload, "WWE 2K16 PC.exe")) || !File.Exists(Path.Combine(payload, "bin", "ui.dat")))
            throw new InvalidDataException("This release ZIP is missing launcher files.");

        Apply(payload, AppContext.BaseDirectory);
        owner.Close();
    }

    // The launcher replaces its own files itself: Windows lets a running .exe or .dll be renamed, so each old file is
    // moved aside as "*.old", the new one is copied in its place and the new launcher is started. No script is written or
    // run (an unsigned program that starts a hidden PowerShell to overwrite itself looks like malware to antivirus tools).
    static void Apply(string payload, string installRoot)
    {
        // Built before any file moves: a single-file program must not have to load new code from its replaced .exe.
        var restart = new Process
        {
            StartInfo = new ProcessStartInfo(Path.Combine(installRoot, "WWE 2K16 PC.exe"))
            {
                UseShellExecute = false,
                WorkingDirectory = installRoot,
            },
        };
        var replaced = new List<(string Dest, string? Old)>();
        try
        {
            foreach (var source in Directory.GetFiles(payload, "*", SearchOption.AllDirectories))
            {
                string dest = Path.Combine(installRoot, Path.GetRelativePath(payload, source));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                string? old = null;
                if (File.Exists(dest))
                {
                    old = dest + OldSuffix;
                    File.Move(dest, old, true);
                }
                replaced.Add((dest, old));
                File.Copy(source, dest);
            }
        }
        catch
        {
            // Put the previous version back: a half-updated folder would not start.
            foreach (var (dest, old) in replaced)
            {
                try
                {
                    if (old != null) File.Move(old, dest, true);
                    else File.Delete(dest);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            throw;
        }
        restart.Start();
    }

    const string OldSuffix = ".old";

    // Removes what the last update moved aside. The previous launcher may still be closing, hence the retries.
    public static async Task RemoveOldFilesAsync()
    {
        string root = AppContext.BaseDirectory;
        for (int attempt = 0; attempt < 10; attempt++)
        {
            bool left = false;
            foreach (var folder in new[] { root, Path.Combine(root, "bin") })
            {
                if (!Directory.Exists(folder)) continue;
                foreach (var file in Directory.GetFiles(folder, "*" + OldSuffix))
                {
                    try { File.Delete(file); }
                    catch (IOException) { left = true; }
                    catch (UnauthorizedAccessException) { left = true; }
                }
            }
            if (!left) return;
            await Task.Delay(1000);
        }
    }
}
