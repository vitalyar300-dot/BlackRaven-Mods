using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace BlackRavenLauncher;

/// <summary>Downloads the verified PAK catalog into Content/Paks/~mods without touching unrelated files.</summary>
internal static class PakInstaller
{
    private const string ManifestUrl = "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/manifest.json";
    private const string FileUrlPrefix = "https://media.githubusercontent.com/media/vitalyar300-dot/BlackRaven-Mods/main/files/blackraven-pve-client/";
    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(20) })
    {
        Timeout = TimeSpan.FromMinutes(20)
    };

    private sealed record PakFile(string Name, string Url, string Sha256, long Size);

    internal sealed record SyncResult(int Installed, int Updated, int Current);

    internal static async Task<SyncResult> SyncAsync(string gameRoot, IProgress<string>? progress, CancellationToken token, HttpClient? testHttp = null)
    {
        var http = testHttp ?? Http;
        // The existing installer validates that this is a local SCUM client and the game is closed.
        PluginInstaller.EnsureModsDirectory(gameRoot);
        var target = Path.Combine(gameRoot, "SCUM", "Content", "Paks", "~mods");
        CheckPaksDirectory(target);
        var entries = await GetManifestAsync(http, token);
        Directory.CreateDirectory(target);
        CheckPaksDirectory(target);
        var verified = 0;
        var installed = 0;
        var updated = 0;
        var current = 0;
        foreach (var file in entries)
        {
            token.ThrowIfCancellationRequested();
            var destination = Path.Combine(target, file.Name);
            if (File.Exists(destination) && IsLink(destination))
                throw new InvalidDataException("PAK является ссылкой на другую папку: " + file.Name);
            if (File.Exists(destination) && await MatchesAsync(destination, file, token))
            {
                verified++;
                current++;
                progress?.Report($"PAK: {verified}/{entries.Count} уже актуален · {file.Name}");
                continue;
            }
            progress?.Report($"PAK: загружаем {file.Name} ({verified + 1}/{entries.Count})");
            var staging = Path.Combine(target, ".blackraven-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, file.Url);
                request.Headers.UserAgent.ParseAdd("BLACK-RAVEN-PVE/0.4.22");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromMinutes(20));
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri?.AbsoluteUri != file.Url)
                    throw new InvalidDataException("GitHub не вернул ожидаемый PAK: " + file.Name);
                if (response.Content.Headers.ContentLength is long length && length != file.Size)
                    throw new InvalidDataException("Размер PAK не совпал: " + file.Name);
                await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token))
                await using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous))
                {
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
                    long received = 0;
                    try
                    {
                        while (true)
                        {
                            var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token);
                            if (read == 0) break;
                            received += read;
                            if (received > file.Size) throw new InvalidDataException("PAK больше ожидаемого: " + file.Name);
                            hasher.AppendData(buffer, 0, read);
                            await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token);
                        }
                    }
                    finally { ArrayPool<byte>.Shared.Return(buffer); }
                    await output.FlushAsync(timeout.Token);
                    if (received != file.Size || !Convert.ToHexString(hasher.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("SHA-256 PAK не совпала: " + file.Name);
                }
                token.ThrowIfCancellationRequested();
                PluginInstaller.EnsureModsDirectory(gameRoot);
                CheckPaksDirectory(target);
                // Preserve previous bytes if the destination must be replaced.
                if (File.Exists(destination))
                {
                    var backup = Path.Combine(target, ".blackraven-" + Guid.NewGuid().ToString("N") + ".bak");
                    if (IsLink(destination)) throw new InvalidDataException("PAK является ссылкой: " + file.Name);
                    File.Replace(staging, destination, backup);
                    updated++;
                    try { File.Delete(backup); } catch (IOException) { }
                }
                else
                {
                    File.Move(staging, destination);
                    installed++;
                }
                verified++;
                progress?.Report($"PAK: установлено {verified}/{entries.Count} · {file.Name}");
            }
            finally { if (File.Exists(staging)) File.Delete(staging); }
        }
        return new SyncResult(installed, updated, current);
    }

    internal static int CountInstalled(string gameRoot)
    {
        try
        {
            var paks = Path.Combine(gameRoot, "SCUM", "Content", "Paks", "~mods");
            var plugins = Path.Combine(gameRoot, "SCUM", "Mods");
            var count = Directory.Exists(paks) && !IsLink(paks)
                ? Directory.EnumerateFiles(paks, "*", SearchOption.TopDirectoryOnly).Count(f => f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase)) : 0;
            if (Directory.Exists(plugins) && !IsLink(plugins))
                count += Directory.EnumerateDirectories(plugins).Count(d => !IsLink(d) &&
                    Directory.EnumerateFiles(d, "*.uplugin", SearchOption.TopDirectoryOnly).Any());
            return count;
        }
        catch (IOException) { return 0; }
        catch (UnauthorizedAccessException) { return 0; }
    }

    private static void CheckPaksDirectory(string path)
    {
        var paks = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(paks) || IsLink(paks) || (Directory.Exists(path) && IsLink(path)))
            throw new InvalidDataException("Недопустимый путь Content/Paks/~mods.");
    }

    private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static async Task<bool> MatchesAsync(string path, PakFile file, CancellationToken token)
    {
        if (new FileInfo(path).Length != file.Size || IsLink(path)) return false;
        await using var input = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(input, token)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<IReadOnlyList<PakFile>> GetManifestAsync(HttpClient http, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ManifestUrl);
        request.Headers.UserAgent.ParseAdd("BLACK-RAVEN-PVE/0.4.22");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK || response.RequestMessage?.RequestUri?.AbsoluteUri != ManifestUrl)
            throw new InvalidDataException("Невозможно получить проверенный каталог PAK.");
        if (response.Content.Headers.ContentLength > 512 * 1024) throw new InvalidDataException("Каталог PAK слишком велик.");
        await using var source = await response.Content.ReadAsStreamAsync(token);
        using var memory = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await source.ReadAsync(buffer, token);
            if (read == 0) break;
            if (memory.Length + read > 512 * 1024) throw new InvalidDataException("Каталог PAK слишком велик.");
            memory.Write(buffer, 0, read);
        }
        using var json = JsonDocument.Parse(memory.ToArray());
        var root = json.RootElement;
        if (root.GetProperty("schemaVersion").GetInt32() != 1) throw new InvalidDataException("Неизвестный каталог PAK.");
        var packages = root.GetProperty("mods");
        if (packages.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Нет списка PAK в каталоге.");
        var result = new List<PakFile>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in packages.EnumerateArray())
        {
            if (package.GetProperty("id").GetString() != "blackraven-pve-client") continue;
            foreach (var file in package.GetProperty("files").EnumerateArray())
            {
                var name = file.GetProperty("name").GetString() ?? "";
                var url = file.GetProperty("url").GetString() ?? "";
                var sha = file.GetProperty("sha256").GetString() ?? "";
                var size = file.GetProperty("size").GetInt64();
                if (name.Length == 0 || name != Path.GetFileName(name) || !name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) ||
                    name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains("..") || !names.Add(name) ||
                    url != FileUrlPrefix + Uri.EscapeDataString(name) || sha.Length != 64 || !sha.All(Uri.IsHexDigit) ||
                    size <= 0 || size > 4L * 1024 * 1024 * 1024)
                    throw new InvalidDataException("Недопустимая запись в каталоге PAK: " + name);
                result.Add(new PakFile(name, url, sha, size));
            }
        }
        if (result.Count == 0 || result.Count > 200) throw new InvalidDataException("Каталог PAK пуст или слишком велик.");
        return result;
    }
}
