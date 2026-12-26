using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace BlackRavenLauncher;

public partial class MainWindow : Window
{
    private const string CatalogUrl = "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/plugin-catalog.json";
    private const string SteamGameUri = "steam://run/513710";
    private const string GameArguments = "-fileopenlog -nobattleye";
    private readonly Action<string> _openSteamUri;
    private readonly Func<string, bool> _confirmRemoval;
    private static readonly HttpClient CatalogHttp = PluginInstaller.CreateHttpClient();
    private readonly string _settingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlackRavenLauncher");
    private CancellationTokenSource? _operation;
    private string? _gameRoot;
    private bool _initialized;
    private bool _liveCatalog;

    public MainWindow() : this(OpenSteamUri, null) { }

    internal MainWindow(Action<string> openSteamUri, Func<string, bool>? confirmRemoval)
    {
        _openSteamUri = openSteamUri ?? throw new ArgumentNullException(nameof(openSteamUri));
        _confirmRemoval = confirmRemoval ?? ConfirmRemoval;
        InitializeComponent();
        var version = typeof(MainWindow).Assembly.GetName().Version;
        VersionText.Text = version is null ? "BLACK RAVEN" : $"BLACK RAVEN  /  {version.ToString(3)}";
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_initialized) return;
        _initialized = true;
        try
        {
            ActivityText.Text = "Проверяем обновления Black Raven…";
            var updateProgress = new Progress<string>(message => ActivityText.Text = message);
            if (await LauncherAutoUpdater.CheckAndStartAsync(CancellationToken.None, updateProgress)) return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                   HttpRequestException or InvalidDataException or
                                   InvalidOperationException or OperationCanceledException or
                                   System.Text.Json.JsonException)
        {
            ActivityText.Text = "Не удалось проверить обновление: " + ShortText(ex.Message, 140);
            try
            {
                Directory.CreateDirectory(_settingsDirectory);
                File.AppendAllText(Path.Combine(_settingsDirectory, "launcher-update.log"),
                    $"[{DateTimeOffset.Now:O}] Update check failed: {ex}{Environment.NewLine}");
            }
            catch (Exception logError) when (logError is IOException or UnauthorizedAccessException) { }
        }
        await RunOperationAsync("Ищем установленный клиент SCUM…", async token =>
        {
            _gameRoot = await Task.Run(LoadOrDetectRoot, token);
            token.ThrowIfCancellationRequested();
            UpdateControls();
            await LoadCatalogAsync(token);
        });
    }

    private async void RefreshCatalog_Click(object sender, RoutedEventArgs e) =>
        await RunOperationAsync("Получаем проверенный каталог…", async token => { await LoadCatalogAsync(token); });

    private async Task<IReadOnlyList<PluginPackage>> LoadCatalogAsync(CancellationToken token)
    {
        _liveCatalog = false;
        PackageList.ItemsSource = null;
        PackageList.Visibility = Visibility.Collapsed;
        EmptyCatalogPanel.Visibility = Visibility.Visible;
        EmptyCatalogText.Text = "Получаем список доступных пакетов.";
        CatalogStateText.Text = "Проверка каталога…";
        UpdateControls();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var packages = await PluginInstaller.DownloadCatalogAsync(CatalogHttp, CatalogUrl, timeout.Token);
            token.ThrowIfCancellationRequested();
            var items = packages.Select(package => new CatalogEntry(package)).ToArray();
            _liveCatalog = true;
            PackageList.ItemsSource = items;
            PackageList.Visibility = items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            EmptyCatalogPanel.Visibility = items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            CatalogStateText.Text = items.Length == 0 ? "Нет пакетов для установки" : $"Доступно пакетов: {items.Length}";
            EmptyCatalogText.Text = "В проверенном каталоге пока нет пакетов. Существующие моды не затронуты.";
            ActivityText.Text = items.Length == 0 ? "Каталог проверен. Моды не загружались."
                : "Каталог проверен. Все пакеты можно установить одной кнопкой.";
            return packages;
        }
        catch
        {
            _liveCatalog = false;
            PackageList.ItemsSource = null;
            PackageList.Visibility = Visibility.Collapsed;
            EmptyCatalogPanel.Visibility = Visibility.Visible;
            EmptyCatalogText.Text = "Каталог не получен или не прошёл проверку. Пакеты не изменены.";
            CatalogStateText.Text = "Каталог недоступен";
            throw;
        }
    }

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null) return;
        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку установленного клиента SCUM",
            Multiselect = false
        };
        if (_gameRoot is not null) dialog.InitialDirectory = _gameRoot;
        if (dialog.ShowDialog(this) != true) return;
        var root = ValidateClientRoot(dialog.FolderName);
        if (root is null)
        {
            ActivityText.Text = "В этой папке не найден установленный клиент SCUM.";
            MessageBox.Show(this, "Укажите папку клиента из Steam: каталог, содержащий SCUM/Binaries/Win64/SCUM.exe.",
                "Папка игры не распознана", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _gameRoot = root;
        try
        {
            SaveSettings(root);
            ActivityText.Text = "Папка клиента SCUM выбрана.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ActivityText.Text = "Папка выбрана, но сохранить её для следующего запуска не удалось.";
        }
        UpdateControls();
    }

    private async void InstallPackage_Click(object sender, RoutedEventArgs e) => await SyncModsAsync();

    private async void UpdateMods_Click(object sender, RoutedEventArgs e) => await SyncModsAsync();

    private async Task SyncModsAsync()
    {
        if (_operation is not null) return;
        if (ValidateClientRoot(_gameRoot) is not string root)
        {
            ActivityText.Text = "Выберите папку установленного клиента SCUM.";
            UpdateControls();
            return;
        }

        await RunOperationAsync("Проверяем актуальный каталог…", async token =>
        {
            // Reload before writing: an unavailable catalogue is different from a verified empty one.
            var packages = await LoadCatalogAsync(token);
            ActivityText.Text = "Подготавливаем папку Mods…";
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                PluginInstaller.EnsureModsDirectory(root);
            }, token);

            var completed = 0;
            var installed = 0;
            var updated = 0;
            var upToDate = 0;
            var installing = true;
            PluginPackage? current = null;
            try
            {
                foreach (var package in packages)
                {
                    token.ThrowIfCancellationRequested();
                    current = package;
                    var number = completed + 1;
                    ActivityText.Text = $"Пакет {number} из {packages.Count}: {package.Id}";
                    var progress = new Progress<string>(message =>
                    {
                        if (installing && completed == number - 1 && _operation?.Token == token &&
                            !token.IsCancellationRequested)
                            ActivityText.Text = ShortText($"Пакет {number} из {packages.Count} · {message}", 220);
                    });
                    var result = await Task.Run(
                        () => PluginInstaller.InstallAsync(root, package, CatalogHttp, progress, token), token);
                    switch (result)
                    {
                        case PluginSyncResult.Installed: installed++; break;
                        case PluginSyncResult.Updated: updated++; break;
                        case PluginSyncResult.Current: upToDate++; break;
                    }
                    completed++;
                }

                current = null;
                var syncingPaks = true;
                var pakProgress = new Progress<string>(message =>
                {
                    if (syncingPaks && _operation?.Token == token && !token.IsCancellationRequested)
                        ActivityText.Text = ShortText(message, 220);
                });
                PakInstaller.SyncResult paks;
                try { paks = await PakInstaller.SyncAsync(root, pakProgress, token); }
                finally { syncingPaks = false; }
                installed += paks.Installed;
                updated += paks.Updated;
                upToDate += paks.Current;
                ActivityText.Text = installed + updated == 0
                    ? $"Обновлений нет. Все моды актуальны: {upToDate}."
                    : $"Готово! Обновлено: {updated} · Установлено: {installed} · Актуальны: {upToDate}.";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                ActivityText.Text = $"Установка отменена. Установлено пакетов: {completed} из {packages.Count}.";
            }
            catch (OperationCanceledException)
            {
                ActivityText.Text = $"Время загрузки истекло. Установлено пакетов: {completed} из {packages.Count}.";
            }
            catch (Exception ex) when (IsOperationError(ex))
            {
                ActivityText.Text = $"Не удалось установить {current?.Id ?? "пакет"}. Установлено: " +
                    $"{completed} из {packages.Count}. {ShortText(ex.Message, 170)}";
            }
            finally
            {
                installing = false;
            }
        });
    }

    private async Task RunOperationAsync(string opening, Func<CancellationToken, Task> work)
    {
        if (_operation is not null) return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        UpdateControls();
        ActivityText.Text = opening;
        try
        {
            await work(operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            ActivityText.Text = "Операция отменена.";
        }
        catch (OperationCanceledException)
        {
            ActivityText.Text = "Сервер не ответил вовремя. Повторите попытку.";
        }
        catch (Exception ex) when (IsOperationError(ex))
        {
            ActivityText.Text = "Не удалось выполнить операцию. " + ShortText(ex.Message, 220);
        }
        finally
        {
            _operation = null;
            UpdateControls();
        }
    }

    private static bool IsOperationError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or HttpRequestException or
            InvalidDataException or InvalidOperationException or JsonException or ArgumentException;

    private void CancelOperation_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is null) return;
        _operation.Cancel();
        CancelButton.IsEnabled = false;
        ActivityText.Text = "Отменяем операцию…";
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_operation is null) return;
        e.Cancel = true;
        _operation.Cancel();
        CancelButton.IsEnabled = false;
        ActivityText.Text = "Отменяем операцию. Закройте окно после её завершения.";
    }

    private void UpdateControls()
    {
        if (InstallButton is null) return;
        var busy = _operation is not null;
        var gameFound = ValidateClientRoot(_gameRoot) is not null;
        ChooseFolderButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        InstallButton.IsEnabled = !busy && gameFound;
        UpdateModsButton.IsEnabled = !busy && gameFound;
        RemoveButton.IsEnabled = !busy && gameFound;
        PlayButton.IsEnabled = !busy && gameFound;
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = busy && _operation?.IsCancellationRequested == false;
        ActivityProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        GamePathText.Text = gameFound ? _gameRoot! : "Папка не выбрана";
        InstalledModsText.Text = gameFound ? $"Установлено модов: {PakInstaller.CountInstalled(_gameRoot!)} (PAK + папки Mods)" : "Установлено модов: 0";
        GameHintText.Text = gameFound ? "Установка в SCUM/Mods и SCUM/Content/Paks/~mods."
            : "Выберите папку установленного клиента SCUM.";
        InstallHintText.Text = !gameFound ? "Сначала укажите папку игры."
            : !_liveCatalog ? "При установке проверим каталог. Закройте SCUM."
            : "Обновление проверяет обе папки модов и скачивает только изменившиеся файлы.";
    }

    private bool ConfirmRemoval(string root) =>
        MessageBox.Show(this,
            "Убрать из игры моды, установленные этим лаунчером начиная с версии 0.4.20?\n\n" +
            Path.Combine(root, "SCUM", "Mods") +
            "\n\nФайлы будут перенесены в резервную папку, место на диске не освободится. Старые, сторонние и изменённые моды останутся на месте.",
            "Удалить моды Black Raven?", MessageBoxButton.YesNo, MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void RemoveMods_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || ValidateClientRoot(_gameRoot) is not string root) return;
        if (!_confirmRemoval(root))
        {
            ActivityText.Text = "Удаление отменено. Файлы не изменены.";
            return;
        }

        await RunOperationAsync("Проверяем установленные моды перед удалением…", async token =>
        {
            var removed = await Task.Run(() => PluginInstaller.RemoveManagedAsync(root, token), token);
            ActivityText.Text = removed == 0
                ? "Установок с записью лаунчера 0.4.20 или новее не найдено. Файлы не изменены."
                : $"Убрано из игры: {removed}. Копии сохранены: {PluginInstaller.GetRemovedModsDirectory(root)}";
        });
    }

    private static void OpenSteamUri(string uri)
    {
        if (!string.Equals(uri, SteamGameUri, StringComparison.Ordinal))
            throw new InvalidOperationException("Неизвестный адрес запуска Steam.");
        using var request = Process.Start(new ProcessStartInfo(SteamGameUri) { UseShellExecute = true });
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || ValidateClientRoot(_gameRoot) is not string root) return;
        try
        {
            var executable = Path.Combine(root, "SCUM", "Binaries", "Win64", "SCUM.exe");
            var start = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = Path.GetDirectoryName(executable)!,
                Arguments = GameArguments,
                UseShellExecute = false
            };
            using var process = Process.Start(start);
            if (process is null) throw new InvalidOperationException("Не удалось запустить процесс SCUM.");
            ActivityText.Text = "SCUM запускается с параметрами " + GameArguments + ".";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or
                                      NotSupportedException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ActivityText.Text = "Не удалось запустить SCUM: " + ShortText(ex.Message, 170);
        }
    }

    private string? LoadOrDetectRoot()
    {
        try
        {
            var file = Path.Combine(_settingsDirectory, "plugin-installer.settings.json");
            if (File.Exists(file) && new FileInfo(file).Length <= 65536)
            {
                var settings = JsonSerializer.Deserialize<PluginSettings>(File.ReadAllText(file));
                if (ValidateClientRoot(settings?.GameDirectory) is string saved) return saved;
            }

            // Read only the old saved executable as a way to locate the client.
            // Never copy an old catalog URL, launch settings, or other legacy values.
            var legacy = Path.Combine(_settingsDirectory, "settings.json");
            if (File.Exists(legacy) && new FileInfo(legacy).Length <= 65536)
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(legacy));
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("GameExecutable", out var value) &&
                    value.ValueKind == JsonValueKind.String && value.GetString() is string exe &&
                    string.Equals(Path.GetFileName(exe), "SCUM.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe))
                {
                    var folder = Directory.GetParent(Path.GetFullPath(exe))?.Parent?.Parent?.Parent?.FullName;
                    if (ValidateClientRoot(folder) is string saved) return saved;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            // A missing/unreadable preference never enables installation to a guessed path.
        }
        return FindInstalledClient();
    }

    private void SaveSettings(string root)
    {
        Directory.CreateDirectory(_settingsDirectory);
        var target = Path.Combine(_settingsDirectory, "plugin-installer.settings.json");
        var temp = Path.Combine(_settingsDirectory, "plugin-installer.settings-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new PluginSettings { GameDirectory = root }));
            File.Move(temp, target, true);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string? ValidateClientRoot(string? path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (IsClientRoot(full)) return full;
            if (string.Equals(Path.GetFileName(full), "SCUM", StringComparison.OrdinalIgnoreCase) &&
                Directory.GetParent(full)?.FullName is string parent && IsClientRoot(parent))
                return parent;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool IsClientRoot(string root) =>
        (File.Exists(Path.Combine(root, "SCUM", "Binaries", "Win64", "SCUM.exe")) ||
         File.Exists(Path.Combine(root, "SCUM", "Binaries", "Win64", "SCUM-Win64-Shipping.exe"))) &&
        Directory.Exists(Path.Combine(root, "SCUM", "Content", "Paks"));

    private static string? FindInstalledClient()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var registry = RegistryKey.OpenBaseKey(hive, view);
                using var steam = registry.OpenSubKey(@"Software\Valve\Steam");
                AddSteamLibraryRoots(roots, steam?.GetValue("SteamPath") as string ?? steam?.GetValue("InstallPath") as string);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady || drive.DriveType is DriveType.CDRom or DriveType.Removable or DriveType.Network) continue;
                var dir = drive.RootDirectory.FullName;
                AddSteamLibraryRoots(roots, Path.Combine(dir, "SteamLibrary"));
                AddSteamLibraryRoots(roots, Path.Combine(dir, "Program Files (x86)", "Steam"));
                AddSteamLibraryRoots(roots, Path.Combine(dir, "Steam"));
            }
            catch (IOException) { }
        }
        foreach (var root in roots)
        {
            if (ValidateClientRoot(Path.Combine(root, "SCUM")) is string installed) return installed;
        }
        return null;
    }

    private static void AddSteamLibraryRoots(ISet<string> roots, string? steamRoot)
    {
        if (string.IsNullOrWhiteSpace(steamRoot)) return;
        try
        {
            var apps = Path.Combine(steamRoot, "steamapps");
            var common = Path.Combine(apps, "common");
            if (Directory.Exists(common)) roots.Add(common);
            var vdf = Path.Combine(apps, "libraryfolders.vdf");
            if (!File.Exists(vdf) || new FileInfo(vdf).Length > 1024 * 1024) return;
            var text = File.ReadAllText(vdf);
            foreach (Match match in Regex.Matches(text, "\\\"path\\\"\\s+\\\"([^\\\"]+)\\\"", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                var libraryPath = match.Groups[1].Value.Replace("\\\\", "\\");
                var libraryCommon = Path.Combine(libraryPath, "steamapps", "common");
                if (Directory.Exists(libraryCommon)) roots.Add(libraryCommon);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or RegexMatchTimeoutException) { }
    }

    private static string ShortText(string value, int length)
    {
        var clean = value.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length > length ? clean[..length] + "…" : clean;
    }

    private sealed class PluginSettings
    {
        public string? GameDirectory { get; set; }
    }

    private sealed record CatalogEntry(PluginPackage Package)
    {
        public string DisplayName => string.Equals(Package.Id, "plavilna", StringComparison.OrdinalIgnoreCase)
            ? "Black Raven PVE · Плавильня M07" : Package.Id;
        public string Meta => $"Версия {Package.Version}  ·  Файлов: {Package.Files.Count}";
    }
}
