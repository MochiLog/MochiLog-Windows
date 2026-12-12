using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MochiLog_Windows.Services;

public sealed record AvailableUpdate(
    Version Version,
    Uri InstallerUrl,
    string Sha256,
    long Size,
    Uri ReleaseUrl,
    string Notes
);

public static class UpdateService
{
    private const string ReleasesApi =
        "https://api.github.com/repos/MochiLog/MochiLog-Windows/releases?per_page=20";
    private const string InstallerName = "MochiLog-Windows-Setup.exe";
    private const string LegacyInstallerName = "MochiLog-Windows-Alpha-Setup.exe";
    private static readonly HttpClient Client = CreateClient();

    public static Version InstalledVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 1, 0);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MochiLog-Windows-Updater/0.1");
        client.DefaultRequestHeaders.Accept.Add(
            new MediaTypeWithQualityHeaderValue("application/vnd.github+json")
        );
        return client;
    }

    public static async Task<AvailableUpdate?> CheckAsync(CancellationToken cancellation = default)
    {
        using var response = await Client.GetAsync(ReleasesApi, cancellation);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStreamAsync(cancellation)
        );
        AvailableUpdate? newest = null;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
                continue;
            var tag = release.GetProperty("tag_name").GetString()?.TrimStart('v', 'V');
            if (!Version.TryParse(tag, out var version) || version <= InstalledVersion)
                continue;
            var page = release.GetProperty("html_url").GetString();
            if (
                !Uri.TryCreate(page, UriKind.Absolute, out var releaseUrl)
                || releaseUrl.Scheme != Uri.UriSchemeHttps
                || releaseUrl.Host != "github.com"
            )
                continue;
            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                if (
                    (
                        asset.GetProperty("name").GetString() != InstallerName
                        && asset.GetProperty("name").GetString() != LegacyInstallerName
                    )
                    || asset.GetProperty("state").GetString() != "uploaded"
                )
                    continue;
                var url = asset.GetProperty("browser_download_url").GetString();
                var digest = asset.TryGetProperty("digest", out var digestValue)
                    ? digestValue.GetString()
                    : null;
                if (
                    !Uri.TryCreate(url, UriKind.Absolute, out var installerUrl)
                    || installerUrl.Scheme != Uri.UriSchemeHttps
                    || installerUrl.Host != "github.com"
                )
                    continue;
                if (
                    digest is null
                    || !digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                    || digest.Length != 71
                    || !digest[7..].All(Uri.IsHexDigit)
                )
                    continue;
                var size = asset.GetProperty("size").GetInt64();
                if (size is <= 0 or > 500_000_000)
                    continue;
                var info = new AvailableUpdate(
                    version,
                    installerUrl,
                    digest[7..],
                    size,
                    releaseUrl,
                    release.TryGetProperty("body", out var body) ? body.GetString() ?? "" : ""
                );
                if (newest is null || info.Version > newest.Version)
                    newest = info;
            }
        }
        return newest;
    }

    public static async Task<string> DownloadAsync(
        AvailableUpdate update,
        IProgress<long>? progress = null,
        CancellationToken cancellation = default
    )
    {
        var updatesRoot = Path.Combine(StateStore.Root, "Updates");
        var versionFolderName = update.Version.ToString();
        var directory = Path.Combine(updatesRoot, versionFolderName);
        // 過去の更新インストーラーがディスクに残留蓄積しないよう他バージョンフォルダを削除する
        if (Directory.Exists(updatesRoot))
        {
            foreach (var existing in Directory.EnumerateDirectories(updatesRoot))
            {
                if (
                    !string.Equals(
                        Path.GetFileName(existing),
                        versionFolderName,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    try
                    {
                        Directory.Delete(existing, recursive: true);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }
        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, InstallerName);
        if (File.Exists(target) && Verify(target, update))
            return target;
        var temporary = target + ".part";
        try
        {
            using var response = await Client.GetAsync(
                update.InstallerUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellation
            );
            response.EnsureSuccessStatusCode();
            using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                await using var input = await response.Content.ReadAsStreamAsync(cancellation);
                await using var output = new FileStream(
                    temporary,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    81920,
                    useAsync: true
                );
                var buffer = new byte[81920];
                long total = 0;
                while (true)
                {
                    // ストリーム読込の無通信ハングを防ぐためチャンク単位でタイムアウトを設ける
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellation
                    );
                    readTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                    int count;
                    try
                    {
                        count = await input.ReadAsync(buffer, readTimeout.Token);
                    }
                    catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                    {
                        throw new TimeoutException("Update download stalled.");
                    }
                    if (count == 0)
                        break;
                    total += count;
                    if (total > update.Size)
                        throw new InvalidDataException("Update size exceeds release metadata.");
                    hash.AppendData(buffer, 0, count);
                    await output.WriteAsync(buffer.AsMemory(0, count), cancellation);
                    progress?.Report(total);
                }
                await output.FlushAsync(cancellation);
                if (
                    total != update.Size
                    || !Convert
                        .ToHexString(hash.GetHashAndReset())
                        .Equals(update.Sha256, StringComparison.OrdinalIgnoreCase)
                )
                    throw new InvalidDataException(
                        "Update SHA-256 does not match GitHub release metadata."
                    );
            }
            File.Move(temporary, target, true);
            return target;
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }

    private static bool Verify(string path, AvailableUpdate update)
    {
        if (new FileInfo(path).Length != update.Size)
            return false;
        using var stream = File.OpenRead(path);
        return Convert
            .ToHexString(SHA256.HashData(stream))
            .Equals(update.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    public static void LaunchInstallerAfterExit(string path)
    {
        // The installer cannot replace the self-contained .NET runtime while this process
        // still has its DLLs open. Restart only after Setup has finished replacing files.
        var escapedPath = path.Replace("'", "''", StringComparison.Ordinal);
        var appPath =
            Environment.ProcessPath
            ?? throw new IOException("The installed application path is unavailable.");
        var escapedAppPath = appPath.Replace("'", "''", StringComparison.Ordinal);
        var script =
            $"$app = Get-Process -Id {Environment.ProcessId} -ErrorAction SilentlyContinue; "
            + "if ($app -and -not $app.WaitForExit(30000)) { exit 1 }; "
            + $"$setup = Start-Process -FilePath '{escapedPath}' "
            + "-ArgumentList '/SILENT /NORESTART /CLOSEAPPLICATIONS /NORESTARTAPPLICATIONS' "
            + "-PassThru -ErrorAction Stop; "
            + "if (-not $setup -or -not $setup.WaitForExit(900000)) { exit 1 }; "
            + $"if ($setup.ExitCode -eq 0 -and (Test-Path -LiteralPath '{escapedAppPath}')) "
            + $"{{ Start-Process -FilePath '{escapedAppPath}' }}";
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-WindowStyle");
        start.ArgumentList.Add("Hidden");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(encoded);
        if (Process.Start(start) is null)
            throw new IOException("The updater helper did not start.");
    }
}
