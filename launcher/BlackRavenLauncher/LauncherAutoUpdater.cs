using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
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
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(stagedFile)));
        var helper = new ProcessStartInfo(stagedFile)
        {
            UseShellExecute = true
        };
        helper.ArgumentList.Add("--apply-update");
        helper.ArgumentList.Add(Environment.ProcessId.ToString());
        helper.ArgumentList.Add(target);
        helper.ArgumentList.Add(stagedFile);
        helper.ArgumentList.Add(hash);
        using var process = Process.Start(helper);
        if (process is null) throw new InvalidOperationException("Не удалось запустить помощник обновления.");
    }
}