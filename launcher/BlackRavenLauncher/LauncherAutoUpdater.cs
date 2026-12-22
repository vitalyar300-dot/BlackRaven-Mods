using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;

namespace BlackRavenLauncher;

/// <summary>Downloads an authenticated GitHub release and hands off replacement to a separate process.</summary>
internal static class LauncherAutoUpdater
{
    private const string ReleaseApi = "https://api.github.com/repos/vitalyar300-dot/BlackRaven-Mods/releases/latest";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };

    internal static async Task<bool> CheckAndStartAsync(CancellationToken token, IProgress<string>? progress = null)
    {
        using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
        check.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseApi);
        request.Headers.UserAgent.ParseAdd("BLACK-RAVEN/" + GetCurrentVersion());
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, check.Token);
        response.EnsureSuccessStatusCode();
        using var release = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(check.Token));
        var root = release.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean()) return false;
        var versionText = root.GetProperty("tag_name").GetString()?.TrimStart('v', 'V');
        if (!Version.TryParse(versionText, out var latest) || latest <= GetCurrentVersion()) return false;

        var assets = root.GetProperty("assets").EnumerateArray().ToArray();
        var executable = assets.FirstOrDefault(a => a.GetProperty("name").GetString() == "BLACK-RAVEN.exe");
        var checksum = assets.FirstOrDefault(a => a.GetProperty("name").GetString() == "BLACK-RAVEN.exe.sha256");
        if (executable.ValueKind == JsonValueKind.Undefined || checksum.ValueKind == JsonValueKind.Undefined)
            throw new InvalidDataException("В GitHub Releases нет BLACK-RAVEN.exe и его SHA-256.");
        progress?.Report("Доступно обновление " + latest + ". Проверяем контрольную сумму…");
        var fileUrl = VerifiedReleaseUrl(executable.GetProperty("browser_download_url").GetString(), root.GetProperty("tag_name").GetString()!, "BLACK-RAVEN.exe");
        var checksumUrl = VerifiedReleaseUrl(checksum.GetProperty("browser_download_url").GetString(), root.GetProperty("tag_name").GetString()!, "BLACK-RAVEN.exe.sha256");
        var expectedSize = executable.GetProperty("size").GetInt64();
        if (expectedSize < 1024 * 1024 || expectedSize > 500L * 1024 * 1024)
            throw new InvalidDataException("Недопустимый размер обновления.");

        using var checksumResponse = await Http.GetAsync(checksumUrl, check.Token);
        checksumResponse.EnsureSuccessStatusCode();
        var checksumText = await checksumResponse.Content.ReadAsStringAsync(check.Token);
        var expectedSha = checksumText.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        if (expectedSha.Length != 64 || !expectedSha.All(Uri.IsHexDigit))
            throw new InvalidDataException("Некорректная SHA-256 обновления.");

        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BlackRavenLauncher", "updates");
        Directory.CreateDirectory(directory);
        var stagedFile = Path.Combine(directory, "BLACK-RAVEN-" + latest + "-" + Guid.NewGuid().ToString("N") + ".update.exe");
        try
        {
            progress?.Report("Скачиваем BLACK RAVEN " + latest + "…");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(15));
            using var download = await Http.GetAsync(fileUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            download.EnsureSuccessStatusCode();
            await using (var source = await download.Content.ReadAsStreamAsync(timeout.Token))
            await using (var output = new FileStream(stagedFile, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[128 * 1024];
                long total = 0;
                var lastPercent = -1;
                while (true)
                {
                    var count = await source.ReadAsync(buffer, timeout.Token);
                    if (count == 0) break;
                    total += count;
                    if (total > expectedSize) throw new InvalidDataException("Обновление больше объявленного размера.");
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                    var percent = (int)(100 * total / expectedSize);
                    if (percent > lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report("Скачиваем BLACK RAVEN " + latest + " — " + percent + "%");
                    }
                }
            }
            progress?.Report("Проверяем целостность EXE…");
            if (new FileInfo(stagedFile).Length != expectedSize)
                throw new InvalidDataException("Размер скачанного EXE не совпал с GitHub Release.");
            await using (var stream = File.OpenRead(stagedFile))
            {
                var actualSha = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                if (!actualSha.Equals(expectedSha, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма скачанного EXE не совпала.");
            }

            progress?.Report("Перезапускаем лаунчер для замены старой версии…");
            StartReplacement(stagedFile);
            Application.Current.Shutdown();
            return true;
        }
        catch
        {
            try { File.Delete(stagedFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private static Version GetCurrentVersion() =>
        typeof(LauncherAutoUpdater).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);

    private static Uri VerifiedReleaseUrl(string? url, string tag, string filename)
    {
        var expected = "https://github.com/vitalyar300-dot/BlackRaven-Mods/releases/download/" + tag + "/" + filename;
        if (!string.Equals(url, expected, StringComparison.Ordinal) ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new InvalidDataException("Неожиданный адрес файла обновления.");
        return uri;
    }

    private static void StartReplacement(string stagedFile)
    {
        var target = Environment.ProcessPath ?? throw new InvalidOperationException("Неизвестен путь лаунчера.");
        var log = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BlackRavenLauncher", "launcher-update.log");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var targetVersion = FileVersionInfo.GetVersionInfo(stagedFile).FileVersion ?? "0.0.0.0";
        var script = @"
$ErrorActionPreference = 'Stop'
$target = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__TARGET__'))
$download = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__DOWNLOAD__'))
$log = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__LOG__'))
$desktop = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__DESKTOP__'))
$parentPid = __PID__
$backup = $target + '.br-backup-' + (Get-Date -Format 'yyyyMMddHHmmss')
function Log([string]$message) { try { Add-Content -LiteralPath $log -Value ('[' + (Get-Date -Format o) + '] ' + $message) -Encoding UTF8 } catch {} }
try {
    Log ('Updater started for ' + $target)
    try { Wait-Process -Id $parentPid -Timeout 120 -ErrorAction Stop } catch {}
    if (Get-Process -Id $parentPid -ErrorAction SilentlyContinue) { throw 'Старый лаунчер не закрылся.' }
    if (-not (Test-Path -LiteralPath $download -PathType Leaf)) { throw 'Скачанный EXE не найден.' }
    Move-Item -LiteralPath $target -Destination $backup -ErrorAction Stop
    try {
        Move-Item -LiteralPath $download -Destination $target -ErrorAction Stop
        $process = Start-Process -FilePath $target -PassThru -ErrorAction Stop
        if ($null -eq $process) { throw 'Новая версия не запущена.' }
        Start-Sleep -Seconds 2
        $process.Refresh()
        if ($process.HasExited) { throw 'Новая версия закрылась сразу после запуска.' }
        $installedVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($target).FileVersion
        Log ('Installed EXE version=' + $installedVersion)
        $expectedVersion = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__EXPECTED_VERSION__'))
        if ([version]$installedVersion -ne [version]$expectedVersion) { throw 'Версия установленного файла не совпала с обновлением.' }
        Log ('Installed and launched new launcher PID=' + $process.Id)
        try { Remove-Item -LiteralPath $backup -Force -ErrorAction Stop }
        catch { Log ('Old executable backup could not be removed: ' + $_.Exception.Message) }
        # A player may keep an older desktop copy while launching the updater from another folder.
        # Replace known older desktop copies with the verified release so they work on the next launch.
        if (Test-Path -LiteralPath $desktop -PathType Container) {
            foreach ($name in @('BLACK-RAVEN.exe', 'BlackRavenLauncher.exe')) {
                $candidate = Join-Path $desktop $name
                if ([string]::Equals($candidate, $target, [StringComparison]::OrdinalIgnoreCase)) { continue }
                if (-not (Test-Path -LiteralPath $candidate -PathType Leaf)) { continue }
                try {
                    $details = [Diagnostics.FileVersionInfo]::GetVersionInfo($candidate)
                    $version = $null
                    if ([version]::TryParse($details.FileVersion, [ref]$version) -and $version -lt [version]$installedVersion) {
                        $candidateBackup = $candidate + '.br-backup'
                        if (Test-Path -LiteralPath $candidateBackup) { Remove-Item -LiteralPath $candidateBackup -Force -ErrorAction Stop }
                        Move-Item -LiteralPath $candidate -Destination $candidateBackup -ErrorAction Stop
                        try {
                            Copy-Item -LiteralPath $target -Destination $candidate -ErrorAction Stop
                            $desktopVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($candidate).FileVersion
                            if ([version]$desktopVersion -ne [version]$installedVersion) { throw 'Desktop launcher version mismatch.' }
                            Remove-Item -LiteralPath $candidateBackup -Force -ErrorAction Stop
                            Log ('Updated desktop launcher ' + $candidate + ' from ' + $version + ' to ' + $desktopVersion)
                        } catch {
                            if (Test-Path -LiteralPath $candidate) { Remove-Item -LiteralPath $candidate -Force -ErrorAction SilentlyContinue }
                            Move-Item -LiteralPath $candidateBackup -Destination $candidate -ErrorAction SilentlyContinue
                            throw
                        }
                    }
                } catch { Log ('Desktop cleanup skipped ' + $candidate + ': ' + $_.Exception.Message) }
            }
        }
    } catch {
        Log ('Installation failed, rolling back: ' + $_.Exception.Message)
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force -ErrorAction Stop }
        Move-Item -LiteralPath $backup -Destination $target -ErrorAction Stop
        Start-Process -FilePath $target -ErrorAction Stop
    }
} catch {
    Log ('Updater error: ' + $_.Exception.ToString())
    if (-not (Test-Path -LiteralPath $target) -and (Test-Path -LiteralPath $backup)) {
        Move-Item -LiteralPath $backup -Destination $target -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $target) { Start-Process -FilePath $target -ErrorAction SilentlyContinue }
}";
        script = script.Replace("__TARGET__", Convert.ToBase64String(Encoding.UTF8.GetBytes(target)))
            .Replace("__DOWNLOAD__", Convert.ToBase64String(Encoding.UTF8.GetBytes(stagedFile)))
            .Replace("__LOG__", Convert.ToBase64String(Encoding.UTF8.GetBytes(log)))
            .Replace("__DESKTOP__", Convert.ToBase64String(Encoding.UTF8.GetBytes(desktop)))
            .Replace("__EXPECTED_VERSION__", Convert.ToBase64String(Encoding.UTF8.GetBytes(targetVersion)))
            .Replace("__PID__", Environment.ProcessId.ToString());
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var start = new ProcessStartInfo("powershell.exe")
        {
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded,
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden
        };
        using var helper = Process.Start(start);
        if (helper is null) throw new InvalidOperationException("Не удалось запустить помощник обновления.");
    }
}
