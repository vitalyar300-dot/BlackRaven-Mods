using System.Buffers;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BlackRavenLauncher;

public sealed record PluginFile(string Path, string Url, string Sha256, long Size);
public sealed record PluginPackage(string Id, string Version, IReadOnlyList<PluginFile> Files);
public enum PluginSyncResult { Installed, Updated, Current }

/// <summary>Installs content bundles with SHA-256 integrity verification; signatures are optional.</summary>
public static class PluginInstaller
{
    private const string Repo = "vitalyar300-dot/BlackRaven-Mods";
    private const string ExcludedPlugin = "pacodezda";
    private const string Platform = "Content/Paks/WindowsNoEditor/";
    private const string ManagedFile = ".blackraven-plugin-install.json";
    private const int MaxManifestBytes = 512 * 1024;
    private const int MaxTextBytes = 1024 * 1024;
    private const long MaxFileBytes = 4L * 1024 * 1024 * 1024;
    private const long MaxBundleBytes = 16L * 1024 * 1024 * 1024;
    private static readonly StringComparer FileNames = StringComparer.OrdinalIgnoreCase;
    private static readonly ConditionalWeakTable<HttpClient, object> Clients = new();
    private static readonly Regex IdPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex VersionPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9._+-]{0,63}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex NamePattern = new(@"\A[A-Za-z0-9_][A-Za-z0-9_.-]{0,139}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex RefPattern = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,95}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex HashPattern = new(@"\A[A-Fa-f0-9]{64}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static HttpClient CreateHttpClient() => Register(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    }) { Timeout = TimeSpan.FromMinutes(10) });

#if PLUGIN_INSTALLER_TESTS
    internal static HttpClient CreateTestHttpClient(HttpMessageHandler handler)
        => Register(new HttpClient(handler));
#endif

#if PLUGIN_INSTALLER_TESTS
    internal static Action? BeforeInstallCommitForTests { get; set; }
#endif

    private static HttpClient Register(HttpClient client)
    {
        Clients.Add(client, new object());
        return client;
    }

    private static void CheckClient(HttpClient client)
    {
        if (client is null || !Clients.TryGetValue(client, out _))
            throw new InvalidOperationException("Для пакетов нужен HTTP-клиент без переадресации от PluginInstaller.CreateHttpClient().");
    }

    public static async Task<IReadOnlyList<PluginPackage>> DownloadCatalogAsync(
        HttpClient http, string url, CancellationToken token)
    {
        CheckClient(http);
        var uri = CheckUrl(url, null, null);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        CheckResponse(response, uri);
        if (response.Content.Headers.ContentLength is > MaxManifestBytes)
            throw Invalid("Каталог слишком большой.");
        await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var n = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (n == 0) break;
            if (bytes.Length + n > MaxManifestBytes) throw Invalid("Каталог слишком большой.");
            bytes.Write(buffer, 0, n);
        }
        var catalog = ValidateCatalog(new UTF8Encoding(false, true).GetString(bytes.ToArray()).TrimStart('\uFEFF'));
        foreach (var package in catalog)
        {
            foreach (var file in package.Files)
            {
                // A moving branch (main) is only the trusted entry point for the catalog.
                // Individual files may be pinned to a single immutable commit so their
                // content remains verifiable as main advances. CheckPackage already
                // enforces that all files in one plugin share the same repository ref.
                var catalogRef = RepositoryRef(uri);
                var fileRef = RepositoryRef(new Uri(file.Url));
                if (!StringComparer.Ordinal.Equals(catalogRef, fileRef) &&
                    !(StringComparer.Ordinal.Equals(catalogRef, "main") && IsFullCommitSha(fileRef)))
                    throw Invalid($"Файл {file.Path} относится к другой версии каталога.");
            }
        }
        return catalog;
    }

    public static Task<IReadOnlyList<PluginPackage>> DownloadCatalogAsync(
        string url, HttpClient http, CancellationToken token) => DownloadCatalogAsync(http, url, token);

    public static IReadOnlyList<PluginPackage> ValidateCatalog(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (Encoding.UTF8.GetByteCount(json) > MaxManifestBytes) throw Invalid("Каталог слишком большой.");
        using var data = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 12 });
        var root = data.RootElement;
        Members(root, "schemaVersion", "plugins");
        if (root.GetProperty("schemaVersion").ValueKind != JsonValueKind.Number || !root.GetProperty("schemaVersion").TryGetInt32(out var schema) || schema != 1)
            throw Invalid("Неподдерживаемая версия каталога плагинов.");
        var plugins = root.GetProperty("plugins");
        if (plugins.ValueKind != JsonValueKind.Array || plugins.GetArrayLength() > 128)
            throw Invalid("Недопустимый список плагинов.");
        var packages = new List<PluginPackage>();
        var ids = new HashSet<string>(FileNames);
        foreach (var item in plugins.EnumerateArray())
        {
            Members(item, "id", "version", "files");
            var list = item.GetProperty("files");
              if (list.ValueKind != JsonValueKind.Array || list.GetArrayLength() is < 3 or > 128)
                throw Invalid("Недопустимый список файлов пакета.");
            var files = new List<PluginFile>();
            foreach (var entry in list.EnumerateArray())
            {
                Members(entry, "path", "url", "sha256", "size");
                if (entry.GetProperty("size").ValueKind != JsonValueKind.Number || !entry.GetProperty("size").TryGetInt64(out var length))
                    throw Invalid("Некорректный размер файла.");
                files.Add(new PluginFile(RequiredString(entry, "path"), RequiredString(entry, "url"),
                    RequiredString(entry, "sha256"), length));
            }
            var package = CheckPackage(new PluginPackage(RequiredString(item, "id"), RequiredString(item, "version"), files));
            // This outfit plugin is intentionally excluded from BLACK RAVEN distribution.
            if (package.Id.Equals(ExcludedPlugin, StringComparison.OrdinalIgnoreCase)) continue;
            if (!ids.Add(package.Id)) throw Invalid("Повторный идентификатор плагина.");
            packages.Add(package);
        }
        return packages.AsReadOnly();
    }

    private static PluginPackage CheckPackage(PluginPackage package)
    {
        if (package is null || package.Id is null || !IdPattern.IsMatch(package.Id) || IsDevice(package.Id) ||
            package.Version is null || !VersionPattern.IsMatch(package.Version) || package.Files is null)
            throw Invalid("Недопустимое имя или версия плагина.");
        var files = package.Files.ToArray();
          if (files.Length is < 3 or > 128) throw Invalid($"Недопустимый список файлов {package.Id}.");
        var paths = new HashSet<string>(FileNames);
        string? sourceRef = null;
        long total = 0;
        foreach (var file in files)
        {
            if (file is null || file.Path is null || file.Sha256 is null || !HashPattern.IsMatch(file.Sha256) ||
                file.Size <= 0 || file.Size > MaxFileBytes || !paths.Add(file.Path))
                throw Invalid($"Некорректный файл или повторяющийся путь в {package.Id}.");
            if (!IsBundlePath(package.Id, file.Path)) throw Invalid($"Недопустимый путь файла: {file.Path}");
            if (!file.Path.StartsWith(Platform, StringComparison.Ordinal) && file.Size > MaxTextBytes)
                throw Invalid($"Файл конфигурации слишком большой: {file.Path}");
            var uri = CheckUrl(file.Url, package.Id, file.Path);
            var fileRef = RepositoryRef(uri);
            if (sourceRef is not null && !StringComparer.Ordinal.Equals(sourceRef, fileRef))
                throw Invalid("Все файлы плагина должны относиться к одной версии репозитория.");
            sourceRef = fileRef;
            total += file.Size;
            if (total > MaxBundleBytes) throw Invalid("Размер плагина превышает предел.");
        }
          foreach (var required in new[] { package.Id + ".uplugin" })
            if (!files.Any(f => f.Path.Equals(required, StringComparison.Ordinal)))
                throw Invalid($"Отсутствует обязательный файл: {required}");
        if (!files.Any(f => f.Path.Equals("Config/Game.ini", StringComparison.Ordinal)) && !files.Any(f => f.Path.Equals("AssetRegistry.bin", StringComparison.Ordinal)))
            throw Invalid("Отсутствует Game.ini или AssetRegistry.bin.");
        var paks = files.Where(f => Path.GetExtension(f.Path).Equals(".pak", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (paks.Length == 0) throw Invalid("В пакете не найден ни один PAK.");
        foreach (var file in files)
        {
            var ext = Path.GetExtension(file.Path).ToLowerInvariant();
            if (ext == ".sig" && !paths.Contains(ChangeExtension(file.Path, ".pak")))
                throw Invalid($"Подпись не соответствует PAK: {file.Path}");
            if (ext == ".ucas" && !paths.Contains(ChangeExtension(file.Path, ".utoc")) ||
                ext == ".utoc" && !paths.Contains(ChangeExtension(file.Path, ".ucas")))
                throw Invalid($"Неполная пара файлов IoStore: {file.Path}");
        }
        return new PluginPackage(package.Id, package.Version, Array.AsReadOnly(files));
    }

    public static string EnsureModsDirectory(string scumGameDirectory)
    {
        var inner = CheckGameRoot(scumGameDirectory);
        EnsureGameClosed();
        var mods = LocalPath(inner, "Mods");
        EnsureDirectory(mods);
        return mods;
    }

    private static string CheckGameRoot(string scumGameDirectory)
    {
        var outer = Path.GetFullPath(scumGameDirectory);
        if (!Path.IsPathFullyQualified(scumGameDirectory) || outer.StartsWith(@"\\", StringComparison.Ordinal))
            throw Invalid("Выберите локальный каталог установки SCUM.");
        var inner = LocalPath(outer, "SCUM");
        var binaries = LocalPath(inner, "Binaries/Win64");
        RequireDirectory(binaries);
        if (!IsRegularFile(LocalPath(binaries, "SCUM.exe")) &&
            !IsRegularFile(LocalPath(binaries, "SCUM-Win64-Shipping.exe")))
            throw Invalid("В выбранном каталоге не найдена установленная SCUM.");
        return inner;
    }

    public static async Task<PluginSyncResult> InstallAsync(string scumGameDirectory, PluginPackage package, HttpClient http,
        IProgress<string>? progress, CancellationToken token)
    {
        CheckClient(http);
        ArgumentNullException.ThrowIfNull(package);
        if (package.Id.Equals(ExcludedPlugin, StringComparison.OrdinalIgnoreCase))
            throw Invalid("Установка pacodezda через BLACK RAVEN отключена.");
        package = CheckPackage(package);
        var inner = CheckGameRoot(scumGameDirectory);
        var mods = LocalPath(inner, "Mods");
        EnsureGameClosed();
        token.ThrowIfCancellationRequested();
        using var installLock = OpenInstallLock(inner);
        EnsureDirectory(mods);
        var live = LocalPath(mods, package.Id);
        var id = Guid.NewGuid().ToString("N");
        var work = LocalPath(inner, ".blackraven-stage-" + id);
        var staged = LocalPath(work, package.Id);
        var rollback = LocalPath(work, "previous");
        bool priorMoved = false, newInstalled = false;
        try
        {
            token.ThrowIfCancellationRequested();
            var existing = await Task.Run(() => CheckExistingPlugin(live, package.Id, token, package), token).ConfigureAwait(false);
            // The old receipt was verified against the actual tree before it can be reused.
            var receipt = existing ? ReadReceipt(live, package.Id) : null;
            var reusable = (receipt ?? (existing ? package : null))?.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            if (receipt is not null && receipt.Version == package.Version &&
                receipt.Files.Count == package.Files.Count &&
                package.Files.All(f => reusable!.TryGetValue(f.Path, out var old) && SameContent(old, f)))
            {
                Report(progress, $"{package.Id}: уже актуален");
                return PluginSyncResult.Current;
            }
            EnsureDirectory(work);
            EnsureDirectory(staged);
            var index = 0;
            foreach (var file in package.Files)
            {
                token.ThrowIfCancellationRequested();
                ++index;
                if (reusable is not null && reusable.TryGetValue(file.Path, out var old) && SameContent(old, file))
                {
                    Report(progress, $"{package.Id}: {index}/{package.Files.Count} без загрузки · {file.Path}");
                    var source = LocalPath(live, file.Path);
                    var destination = LocalPath(staged, file.Path);
                    RequireDirectory(Path.GetDirectoryName(source)!);
                    if (!IsRegularFile(source)) throw Invalid($"Отсутствует проверенный файл: {file.Path}");
                    EnsureDirectory(Path.GetDirectoryName(destination)!);
                    await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
                    await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
                    await input.CopyToAsync(output, token).ConfigureAwait(false);
                    await output.FlushAsync(token).ConfigureAwait(false);
                    output.Flush(flushToDisk: true);
                }
                else
                {
                    Report(progress, $"{package.Id}: {index}/{package.Files.Count} загружаем {file.Path}");
                    await DownloadFileAsync(staged, package.Id, file, http, token).ConfigureAwait(false);
                }
            }
            CheckDescriptor(LocalPath(staged, package.Id + ".uplugin"));
            await WriteMarkerAsync(staged, package, token).ConfigureAwait(false);
            // Check copied files as well as downloaded files before the atomic replacement.
            await Task.Run(() => VerifyReceipt(staged, package, token), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            EnsureGameClosed();
            RequireDirectory(mods);
            if (await Task.Run(() => CheckExistingPlugin(live, package.Id, token, package), token).ConfigureAwait(false))
            {
                // Both renames stay on the same volume; the prior version is kept until
                // the complete replacement tree is in place. Never delete on the failure path.
                Directory.Move(live, rollback);
                priorMoved = true;
            }

            try
            {
#if PLUGIN_INSTALLER_TESTS
                BeforeInstallCommitForTests?.Invoke();
#endif
                if (GetAttributesOrNull(live) is not null) throw Invalid("Каталог изменился во время установки.");
                RequireDirectory(staged);
                RequireDirectory(mods);
                Directory.Move(staged, live);
                newInstalled = true;
            }
            catch (Exception installError)
            {
                if (priorMoved)
                {
                    try
                    {
                        RequireDirectory(rollback);
                        RequireDirectory(mods);
                        if (GetAttributesOrNull(live) is not null) throw Invalid("Каталог назначения больше не пуст.");
                        Directory.Move(rollback, live);
                        priorMoved = false;
                    }
                    catch (Exception restoreError)
                    {
                        throw new IOException($"Не удалось восстановить старую версию автоматически. Она сохранена здесь: {rollback}",
                            new AggregateException(installError, restoreError));
                    }
                }
                throw;
            }

            Report(progress, $"Установлено: {package.Id} {package.Version}");
            return existing ? PluginSyncResult.Updated : PluginSyncResult.Installed;
        }
        finally
        {
            if (!priorMoved || newInstalled)
            {
                try { DeleteSafeTree(work); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Cleanup is optional and cannot turn an installed plugin into a failed transaction.
                    Report(progress, $"Временная папка сохранена: {work}");
                }
            }
        }
    }

    private static bool SameContent(PluginFile old, PluginFile desired) =>
        old.Size == desired.Size && string.Equals(old.Sha256, desired.Sha256, StringComparison.OrdinalIgnoreCase);

    private static async Task DownloadFileAsync(string stage, string id, PluginFile file, HttpClient http, CancellationToken token)
    {
        var uri = CheckUrl(file.Url, id, file.Path);
        var destination = LocalPath(stage, file.Path);
        var parent = Path.GetDirectoryName(destination)!;
        EnsureDirectory(parent);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = deadline.Token;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        CheckResponse(response, uri);
        var declared = response.Content.Headers.ContentLength;
        if (declared.HasValue && declared.Value != file.Size) throw Invalid($"Размер файла не совпадает: {file.Path}");
        RequireDirectory(parent);
        if (GetAttributesOrNull(destination) is not null) throw Invalid("Конфликт путей в подготовленном пакете.");
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            long length = 0;
            while (true)
            {
                var n = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (n == 0) break;
                length += n;
                if (length > file.Size) throw Invalid($"Получены лишние данные: {file.Path}");
                hash.AppendData(buffer, 0, n);
                await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
            if (length != file.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(file.Sha256)))
                throw Invalid($"Контрольная сумма или размер файла не совпадают: {file.Path}");
            await output.FlushAsync(ct).ConfigureAwait(false);
            output.Flush(flushToDisk: true);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static Stream OpenInstallLock(string inner)
    {
        RequireDirectory(inner);
        var path = LocalPath(inner, ".blackraven-plugin-install.lock");
        if (GetAttributesOrNull(path) is { } attributes &&
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw Invalid("Некорректный файл блокировки установщика.");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
    }

    // Schema 1 only identified a directory; it cannot prove which files the launcher owns.
    private static PluginPackage? ReadReceipt(string directory, string id)
    {
        RequireDirectory(directory);
        var marker = LocalPath(directory, ManagedFile);
        if (!IsRegularFile(marker)) return null;
        if (new FileInfo(marker).Length > MaxManifestBytes) throw Invalid($"Слишком большой журнал установки: {id}.");
        using var record = JsonDocument.Parse(File.ReadAllBytes(marker), new JsonDocumentOptions { MaxDepth = 10 });
        var r = record.RootElement;
        if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("schemaVersion", out var sv) ||
            sv.ValueKind != JsonValueKind.Number || !sv.TryGetInt32(out int schema))
            throw Invalid($"Некорректный журнал установки {id}.");
        if (schema == 1)
        {
            Members(r, "schemaVersion", "id", "version");
            if (RequiredString(r,"id") != id) throw Invalid($"Журнал не соответствует папке {id}.");
            return null;
        }
        if (schema != 2) throw Invalid($"Неизвестный формат журнала установки {id}.");
        Members(r, "schemaVersion", "id", "version", "files");
        if (RequiredString(r,"id") != id) throw Invalid($"Журнал не соответствует папке {id}.");
        var data = r.GetProperty("files");
          if (data.ValueKind != JsonValueKind.Array || data.GetArrayLength() is < 3 or > 128)
            throw Invalid($"Некорректный список файлов {id}.");
        var entries = new List<PluginFile>();
        foreach (var f in data.EnumerateArray())
        {
            Members(f,"path","url","sha256","size");
            var size = f.GetProperty("size");
            if (size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out var length))
                throw Invalid($"Некорректный размер в журнале {id}.");
            entries.Add(new(RequiredString(f,"path"),RequiredString(f,"url"),RequiredString(f,"sha256"),length));
        }
        return CheckPackage(new(id, RequiredString(r,"version"), entries));
    }

    private static HashSet<string> ReceiptDirectories(PluginPackage package)
    {
        var dirs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in package.Files)
            for (var rel = f.Path; rel.LastIndexOf('/') is int pos && pos >= 0;)
            {
                rel = rel[..pos]; dirs.Add(rel);
            }
        return dirs;
    }

    private static void VerifyReceipt(string root, PluginPackage p, CancellationToken token)
    {
        var expected = p.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var dirs = ReceiptDirectories(p);
        var entries = new Stack<string>();
        entries.Push(root);
        while (entries.TryPop(out var dir))
        {
            RequireDirectory(dir);
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                token.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(root,entry).Replace(Path.DirectorySeparatorChar,'/');
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw Invalid($"В папке {p.Id} есть ссылка: {rel}. Изменения отменены.");
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if (!dirs.Remove(rel)) throw Invalid($"В папке {p.Id} есть своя папка: {rel}. Изменения отменены.");
                    entries.Push(entry); continue;
                }
                if (rel == ManagedFile) continue;
                if (!expected.Remove(rel, out var f)) throw Invalid($"В папке {p.Id} есть свой файл: {rel}. Изменения отменены.");
                using var input = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
                if (input.Length != f.Size || !string.Equals(Convert.ToHexString(SHA256.HashData(input)),f.Sha256,StringComparison.OrdinalIgnoreCase))
                    throw Invalid($"Файл {p.Id}/{rel} изменён. Изменения отменены.");
            }
        }
        if (expected.Count != 0 || dirs.Count != 0) throw Invalid($"В папке {p.Id} не хватает файлов установки. Изменения отменены.");
    }

    private static bool CheckExistingPlugin(string live, string id, CancellationToken token, PluginPackage? desired = null)
    {
        if (GetAttributesOrNull(live) is null) return false;
        var receipt = ReadReceipt(live,id);
        if (receipt is null && desired is null)
            throw Invalid($"Для {id} нет полного журнала установки. Существующая папка не изменена.");
        // Adopt an exact manually installed copy only after verifying every byte and directory.
        // Any extra or changed file still prevents the launcher from taking ownership.
        VerifyReceipt(live,receipt ?? desired!,token);
        return true;
    }

    /// <summary>Remove only complete, unmodified installs that have an itemized ownership receipt. No network.</summary>
    public static Task<int> RemoveManagedAsync(string gameRoot, CancellationToken token = default)
        => Task.Run(() => RemoveManaged(gameRoot, token), token);

    public static string GetRemovedModsDirectory(string gameRoot) => LocalPath(CheckGameRoot(gameRoot), ".blackraven-removed");

    private static int RemoveManaged(string gameRoot, CancellationToken token)
    {
        var inner = CheckGameRoot(gameRoot);
        var mods = LocalPath(inner,"Mods");
        EnsureGameClosed(); token.ThrowIfCancellationRequested();
        if (GetAttributesOrNull(mods) is null) return 0;
        RequireDirectory(mods);
        using var installLock = OpenInstallLock(inner);
        var managed = new List<PluginPackage>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(mods))
        {
            token.ThrowIfCancellationRequested();
            var a = File.GetAttributes(entry);
            if ((a & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory) continue;
            var id = Path.GetFileName(entry);
            if (!IdPattern.IsMatch(id) || IsDevice(id)) continue;
            var p = ReadReceipt(entry,id);
            if (p is null) continue;
            VerifyReceipt(entry,p,token);
            managed.Add(p);
        }
        if (managed.Count == 0) return 0;
        var vault = LocalPath(inner,".blackraven-removed");
        var freshVault = GetAttributesOrNull(vault) is null;
        EnsureDirectory(vault);
        if (freshVault && OperatingSystem.IsWindows())
            File.SetAttributes(vault, File.GetAttributes(vault) | FileAttributes.Hidden);
        var when = DateTime.Now.ToString("yyyyMMdd-HHmmssfff",System.Globalization.CultureInfo.InvariantCulture);
        var hold = LocalPath(vault,when + "-" + Guid.NewGuid().ToString("N"));
        if (GetAttributesOrNull(hold) is not null) throw Invalid("Папка временного хранения уже существует.");
        EnsureDirectory(hold);
        var moved = new List<PluginPackage>();
        try
        {
            foreach (var p in managed)
            {
                token.ThrowIfCancellationRequested(); EnsureGameClosed(); RequireDirectory(mods); RequireDirectory(hold);
                var from = LocalPath(mods,p.Id);
                RequireDirectory(from);
                Directory.Move(from,LocalPath(hold,p.Id));
                moved.Add(p);
            }
#if PLUGIN_INSTALLER_TESTS
            AfterRemovalMoveForTests?.Invoke();
#endif
            foreach (var p in moved)
            {
                var staged = LocalPath(hold,p.Id);
                var latest = ReadReceipt(staged,p.Id);
                if (latest is null || latest.Version != p.Version || !latest.Files.SequenceEqual(p.Files))
                    throw Invalid($"Журнал {p.Id} изменился. Удаление отменено.");
                VerifyReceipt(staged,p,token);
            }
            token.ThrowIfCancellationRequested(); EnsureGameClosed();
        }
        catch (Exception ex)
        {
            var notRestored = new List<string>();
            foreach (var p in moved.AsEnumerable().Reverse())
            {
                try
                {
                    RequireDirectory(mods); RequireDirectory(hold);
                    Directory.Move(LocalPath(hold,p.Id),LocalPath(mods,p.Id));
                }
                catch { notRestored.Add(p.Id); }
            }
            if (notRestored.Count != 0) throw new IOException($"Не удалось вернуть {string.Join(", ",notRestored)}. Копии сохранены здесь: {hold}",ex);
            Directory.Delete(hold,false); throw;
        }

        // Commit by leaving intact trees outside discovery. Never purge player data.
        return moved.Count;
    }

#if PLUGIN_INSTALLER_TESTS
    internal static Action? AfterRemovalMoveForTests { get; set; }
#endif


    private static async Task WriteMarkerAsync(string directory, PluginPackage package, CancellationToken token)
    {
        var marker = LocalPath(directory, ManagedFile);
        RequireDirectory(directory);
        await using var output = new FileStream(marker, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096,
            FileOptions.Asynchronous);
        await JsonSerializer.SerializeAsync(output, new { schemaVersion = 2, id = package.Id, version = package.Version, files = package.Files.Select(f => new { path = f.Path, url = f.Url, sha256 = f.Sha256, size = f.Size }) },
            cancellationToken: token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
    }

    private static void CheckDescriptor(string path)
    {
        if (!IsRegularFile(path) || new FileInfo(path).Length > MaxTextBytes) throw Invalid("Некорректный дескриптор плагина.");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { MaxDepth = 16 });
        var descriptor = document.RootElement;
        if (descriptor.ValueKind != JsonValueKind.Object || !descriptor.TryGetProperty("CanContainContent", out var flag) ||
            flag.ValueKind != JsonValueKind.True)
            throw Invalid("Дескриптор не является контентным плагином.");
        var keys = new HashSet<string>(FileNames);
        foreach (var field in descriptor.EnumerateObject())
        {
            if (!keys.Add(field.Name)) throw Invalid("Дескриптор содержит противоречивые поля.");
            if (field.Name.Equals("Modules", StringComparison.OrdinalIgnoreCase) ||
                field.Name.Equals("Plugins", StringComparison.OrdinalIgnoreCase))
            {
                if (field.Value.ValueKind != JsonValueKind.Array || field.Value.GetArrayLength() != 0)
                    throw Invalid("Плагины с C++-модулями или зависимостями не устанавливаются.");
            }
        }
    }

    private static Uri CheckUrl(string url, string? id, string? path)
    {
        if (url is null || url.Length > 1024 || url.Any(c => c <= 32 || c >= 127) ||
            url.IndexOfAny(new[] { '%', '\\', '?', '#', '@' }) >= 0 ||
            !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            !(uri.IdnHost.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
              uri.IdnHost.Equals("media.githubusercontent.com", StringComparison.OrdinalIgnoreCase)) ||
            uri.UserInfo.Length != 0)
            throw Invalid("Разрешены только прямые HTTPS-адреса доверенного каталога.");
        var parts = uri.AbsolutePath.Split('/');
        var media = uri.IdnHost.Equals("media.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
        var offset = media ? 1 : 0;
        if (parts.Length < 5 + offset ||
            (media && !parts[1].Equals("media", StringComparison.Ordinal)) ||
            !parts[1 + offset].Equals(Repo.Split('/')[0], StringComparison.OrdinalIgnoreCase) ||
            !parts[2 + offset].Equals(Repo.Split('/')[1], StringComparison.OrdinalIgnoreCase) ||
            !RefPattern.IsMatch(parts[3 + offset]) || parts[3 + offset].EndsWith('.') ||
            parts[3 + offset].Contains("..", StringComparison.Ordinal))
            throw Invalid("Неизвестный репозиторий или версия каталога.");
        var prefix = media ? "/media" : "";
        var expected = prefix + "/" + Repo + "/" + parts[3 + offset] + "/" +
            (id is null ? "plugin-catalog.json" : "files/plugins/" + id + "/" + path);
        if ((id is null && media) || !uri.AbsolutePath.Equals(expected, StringComparison.Ordinal) ||
            !url.Equals("https://" + uri.IdnHost + expected, StringComparison.Ordinal))
            throw Invalid("Путь загрузки не соответствует разрешённому файлу пакета.");
        return uri;
    }

    private static string RepositoryRef(Uri uri) => uri.AbsolutePath.Split('/')[uri.IdnHost.Equals("media.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ? 4 : 3];

    private static bool IsFullCommitSha(string gitRef) =>
        gitRef.Length == 40 && gitRef.All(Uri.IsHexDigit);

    private static void CheckResponse(HttpResponseMessage response, Uri expected)
    {
        if ((int)response.StatusCode is >= 300 and < 400) throw Invalid("Переадресация загрузки запрещена.");
        if (response.StatusCode != HttpStatusCode.OK ||
            response.RequestMessage?.RequestUri is not Uri actual ||
            !StringComparer.Ordinal.Equals(actual.AbsoluteUri, expected.AbsoluteUri))
            throw Invalid("Доверенный каталог не вернул ожидаемый файл.");
        if (response.Content.Headers.ContentEncoding.Count != 0) throw Invalid("Неожиданный формат ответа каталога.");
    }

    private static bool IsBundlePath(string id, string path)
    {
        if (path.Equals(id + ".uplugin", StringComparison.Ordinal) ||
            path.Equals("Config/Engine.ini", StringComparison.Ordinal) ||
            path.Equals("Config/Game.ini", StringComparison.Ordinal) ||
            path.Equals("AssetRegistry.bin", StringComparison.Ordinal)) return true;
        if (!path.StartsWith(Platform, StringComparison.Ordinal)) return false;
        var name = path[Platform.Length..];
        if (!NamePattern.IsMatch(name) || name.Contains("..", StringComparison.Ordinal) || IsDevice(name)) return false;
        return Path.GetExtension(name).ToLowerInvariant() is ".pak" or ".sig" or ".ucas" or ".utoc";
    }

    private static bool IsDevice(string name)
    {
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
             stem[3] is >= '0' and <= '9');
    }

    private static string ChangeExtension(string path, string extension)
        => path[..path.LastIndexOf('.')] + extension;

    private static string LocalPath(string location, string relative)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location)) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw Invalid("Путь выходит за пределы подготовленного каталога.");
        return path;
    }

    private static FileAttributes? GetAttributesOrNull(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool IsRegularFile(string path)
    {
        var attributes = GetAttributesOrNull(path);
        if (attributes is null) return false;
        if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw Invalid($"Вместо файла обнаружена папка или ссылка: {path}");
        return true;
    }

    private static void RequireDirectory(string path)
    {
        for (var dir = new DirectoryInfo(Path.GetFullPath(path)); dir is not null; dir = dir.Parent)
        {
            var attributes = GetAttributesOrNull(dir.FullName);
            if (attributes is null || (attributes.Value & FileAttributes.Directory) == 0 ||
                (attributes.Value & FileAttributes.ReparsePoint) != 0)
                throw Invalid($"Недопустимый каталог или ссылка: {dir.FullName}");
        }
    }

    private static void EnsureDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        if (GetAttributesOrNull(full) is null)
        {
            var parent = Path.GetDirectoryName(full) ?? throw Invalid("Недопустимый путь установки.");
            EnsureDirectory(parent);
            if (GetAttributesOrNull(full) is null) Directory.CreateDirectory(full);
        }
        RequireDirectory(full);
    }

    private static void ValidateTree(string directory)
    {
        RequireDirectory(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attrs = File.GetAttributes(entry);
            if ((attrs & FileAttributes.ReparsePoint) != 0) throw Invalid($"В каталоге плагина обнаружена ссылка: {entry}");
            if ((attrs & FileAttributes.Directory) != 0) ValidateTree(entry);
        }
    }

    private static void DeleteSafeTree(string directory)
    {
        if (GetAttributesOrNull(directory) is null) return;
        RequireDirectory(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            var attrs = File.GetAttributes(entry);
            if ((attrs & FileAttributes.ReparsePoint) != 0) throw Invalid("Временная папка содержит ссылку.");
            if ((attrs & FileAttributes.Directory) != 0) DeleteSafeTree(entry);
            else File.Delete(entry);
        }
        Directory.Delete(directory, recursive: false);
    }

    private static void EnsureGameClosed()
    {
#if !PLUGIN_INSTALLER_TESTS
        foreach (var name in new[] { "SCUM", "SCUM-Win64-Shipping", "SCUMServer", "SCUMServer-Win64-Shipping" })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var process in processes) process.Dispose();
            if (processes.Length != 0)
                throw new InvalidOperationException("Закройте SCUM перед изменением установленных модов.");
        }
#endif
    }

    private static void Report(IProgress<string>? progress, string text)
    {
        try { progress?.Report(text); }
        catch (InvalidOperationException) { } // A closed UI cannot affect the transaction.
    }

    private static string RequiredString(JsonElement element, string property)
    {
        var value = element.GetProperty(property);
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } s)
            throw Invalid($"Некорректное поле: {property}");
        return s;
    }

    private static void Members(JsonElement element, params string[] exact)
    {
        if (element.ValueKind != JsonValueKind.Object) throw Invalid("Ожидался объект каталога.");
        var keys = new HashSet<string>(exact, StringComparer.Ordinal);
        foreach (var p in element.EnumerateObject())
            if (!keys.Remove(p.Name)) throw Invalid($"Неизвестное или повторяющееся поле: {p.Name}");
        if (keys.Count != 0) throw Invalid("В каталоге отсутствует обязательное поле.");
    }

    private static InvalidDataException Invalid(string message) => new(message);
}
