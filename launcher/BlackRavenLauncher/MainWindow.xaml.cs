using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;

namespace BlackRavenLauncher;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };
    private const string CurrentVersion = "0.4.0";
    private const string LatestReleaseApi = "https://api.github.com/repos/vitalyar300-dot/BlackRaven-Mods/releases/latest";
    private const string ManifestUrl = "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/manifest.json";
    private readonly string _dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlackRavenLauncher");
    private readonly List<ModInfo> _mods = new();
    private string? _gameExecutable;
    private bool _busy;
    private bool _startupSyncDone;

    public MainWindow()
    {
        InitializeComponent();
        Directory.CreateDirectory(_dataDirectory);
        LoadSettings();
        LauncherVersionLabel.Text = "ВЕРСИЯ  ·  " + CurrentVersion;
        _gameExecutable ??= FindScumExecutable();
        UpdateGameStatus();
        RenderCards();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_startupSyncDone) return;
        _startupSyncDone = true;
        if (!await CheckForLauncherUpdateAsync()) return;
        if (!string.IsNullOrWhiteSpace(_gameExecutable))
            await SyncAllModsAsync(showResult: false);
    }

    private async Task<bool> CheckForLauncherUpdateAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            request.Headers.UserAgent.ParseAdd("BlackRavenLauncher/" + CurrentVersion);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            response.EnsureSuccessStatusCode();
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = release.RootElement;
            if (root.TryGetProperty("draft", out var draft) && draft.GetBoolean()) return true;
            if (root.TryGetProperty("prerelease", out var prerelease) && prerelease.GetBoolean()) return true;
            var tag = root.GetProperty("tag_name").GetString()?.TrimStart('v', 'V');
            if (!Version.TryParse(tag, out var latestVersion) || !Version.TryParse(CurrentVersion, out var currentVersion)) return true;
            if (latestVersion <= currentVersion)
            {
                UpdateStatusText.Text = "АКТУАЛЬНАЯ";
                UpdateStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#9BE6B1"));
                UpdateDetailText.Text = "Установлена последняя версия · " + CurrentVersion;
                return true;
            }

            var assets = root.GetProperty("assets").EnumerateArray().ToList();
            var exeAsset = assets.FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), "BLACK-RAVEN.exe", StringComparison.OrdinalIgnoreCase));
            var hashAsset = assets.FirstOrDefault(a => string.Equals(a.GetProperty("name").GetString(), "BLACK-RAVEN.exe.sha256", StringComparison.OrdinalIgnoreCase));
            if (exeAsset.ValueKind == JsonValueKind.Undefined || hashAsset.ValueKind == JsonValueKind.Undefined)
                throw new InvalidDataException("В релизе отсутствует EXE или файл контрольной суммы.");

            UpdateStatusText.Text = "ОБНОВЛЕНИЕ " + tag;
            UpdateStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D18AE8"));
            UpdateDetailText.Text = "Загружаю и проверяю новую версию…";
            DownloadProgressPanel.Visibility = Visibility.Visible;
            DownloadStatusText.Text = "ОБНОВЛЕНИЕ BLACK RAVEN LAUNCHER";
            DownloadPercentText.Text = "…";
            DownloadProgressBar.IsIndeterminate = true;

            var checksumUrl = hashAsset.GetProperty("browser_download_url").GetString()!;
            var expectedHash = (await Http.GetStringAsync(checksumUrl)).Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
            if (expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit)) throw new InvalidDataException("Контрольная сумма релиза имеет неверный формат.");

            var updateDirectory = Path.Combine(_dataDirectory, "updates");
            Directory.CreateDirectory(updateDirectory);
            var updatePath = Path.Combine(updateDirectory, "BLACK-RAVEN-" + tag + ".update.exe");
            using (var download = await Http.GetStreamAsync(exeAsset.GetProperty("browser_download_url").GetString()))
            await using (var output = new FileStream(updatePath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                await download.CopyToAsync(output);
            var actualHash = Convert.ToHexString(await HashFileAsync(updatePath));
            if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(updatePath);
                throw new InvalidDataException("Контрольная сумма EXE не совпала. Обновление отменено.");
            }
            StartVerifiedUpdater(updatePath);
            return false;
        }
        catch
        {
            UpdateStatusText.Text = "ПРОВЕРКА ОТЛОЖЕНА";
            UpdateStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9C38A"));
            UpdateDetailText.Text = "Нет связи с сервером обновлений. Продолжаю запуск игры.";
            return true;
        }
        finally
        {
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private static void StartVerifiedUpdater(string downloadedExe)
    {
        var targetExe = Environment.ProcessPath ?? throw new InvalidOperationException("Не удалось определить путь к лаунчеру.");
        var processId = Environment.ProcessId;
        var script = @"
$target = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__TARGET__'))
$download = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__DOWNLOAD__'))
$parentPid = __PID__
try {
    try { Wait-Process -Id $parentPid -Timeout 120 -ErrorAction Stop } catch { }
    $backup = $target + '.br-backup'
    if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Force }
    try { Move-Item -LiteralPath $target -Destination $backup -Force }
    catch [System.UnauthorizedAccessException] {
        if (-not $env:BR_LAUNCHER_UPDATE_ELEVATED) {
            $env:BR_LAUNCHER_UPDATE_ELEVATED = '1'
            Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-EncodedCommand','__ELEVATED_SCRIPT__')
            exit
        }
        throw
    }
    try {
        Move-Item -LiteralPath $download -Destination $target -Force
        Start-Process -FilePath $target
        Remove-Item -LiteralPath $backup -Force
    } catch {
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
        if (Test-Path -LiteralPath $backup) { Move-Item -LiteralPath $backup -Destination $target -Force }
        if (Test-Path -LiteralPath $target) { Start-Process -FilePath $target }
        Add-Type -AssemblyName PresentationFramework
        [System.Windows.MessageBox]::Show('Не удалось установить обновление. Запущена предыдущая версия. ' + $_.Exception.Message, 'BLACK RAVEN') | Out-Null
    }
} catch {
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show('Не удалось обновить лаунчер: ' + $_.Exception.Message, 'BLACK RAVEN') | Out-Null
    if (Test-Path -LiteralPath $target) { Start-Process -FilePath $target }
}";
        script = script.Replace("__TARGET__", Convert.ToBase64String(Encoding.UTF8.GetBytes(targetExe)))
                       .Replace("__DOWNLOAD__", Convert.ToBase64String(Encoding.UTF8.GetBytes(downloadedExe)))
                       .Replace("__PID__", processId.ToString());
        var elevatedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.Replace("__ELEVATED_SCRIPT__", "")));
        script = script.Replace("__ELEVATED_SCRIPT__", elevatedScript);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var start = new ProcessStartInfo("powershell.exe")
        {
            Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + encoded,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        if (Process.Start(start) is null) throw new InvalidOperationException("Не удалось запустить помощник обновления.");
        Application.Current.Shutdown();
    }

    private void LoadSettings()
    {
        try
        {
            var file = Path.Combine(_dataDirectory, "settings.json");
            if (!File.Exists(file)) return;
            var settings = JsonSerializer.Deserialize<LauncherSettings>(File.ReadAllText(file));
            _gameExecutable = settings?.GameExecutable;
        }
        catch { }
    }

    private void SaveSettings()
    {
        var settings = new LauncherSettings { GameExecutable = _gameExecutable };
        File.WriteAllText(Path.Combine(_dataDirectory, "settings.json"), JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? FindScumExecutable()
    {
        var roots = new List<string>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            var steam = key?.GetValue("SteamPath") as string;
            if (!string.IsNullOrWhiteSpace(steam)) roots.Add(Path.Combine(steam, "steamapps", "common"));
        }
        catch { }
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
        {
            roots.Add(Path.Combine(drive.RootDirectory.FullName, "SteamLibrary", "steamapps", "common"));
            roots.Add(Path.Combine(drive.RootDirectory.FullName, "Program Files (x86)", "Steam", "steamapps", "common"));
        }
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var candidate = Path.Combine(root, "SCUM", "SCUM", "Binaries", "Win64", "SCUM.exe");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private string? GetModsDirectory()
    {
        if (string.IsNullOrWhiteSpace(_gameExecutable) || !File.Exists(_gameExecutable)) return null;
        var gameRoot = Directory.GetParent(Path.GetDirectoryName(_gameExecutable)!)?.Parent?.FullName;
        // SCUM.exe is normally ...\\SCUM\\Binaries\\Win64\\SCUM.exe; ascend to the game content root.
        var binaries = Directory.GetParent(Path.GetDirectoryName(_gameExecutable)!);
        var scumFolder = binaries?.Parent;
        var content = scumFolder is null ? null : Path.Combine(scumFolder.FullName, "Content", "Paks");
        if (content is null || !Directory.Exists(content))
        {
            var current = new DirectoryInfo(Path.GetDirectoryName(_gameExecutable)!);
            while (current is not null && !Directory.Exists(Path.Combine(current.FullName, "Content", "Paks"))) current = current.Parent;
            content = current is null ? null : Path.Combine(current.FullName, "Content", "Paks");
        }
        return content is null ? null : Path.Combine(content, "~mods");
    }

    private void UpdateGameStatus()
    {
        var valid = !string.IsNullOrWhiteSpace(_gameExecutable) && File.Exists(_gameExecutable);
        GameStatus.Text = valid ? "ГОТОВА К ЗАПУСКУ" : "НЕ НАЙДЕНА";
        GameStatus.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(valid ? "#9BE6B1" : "#E7A0B1"));
        GamePathLabel.Text = valid ? Path.GetDirectoryName(_gameExecutable) ?? _gameExecutable! : "Укажи папку игры в настройках";
    }

    private void RenderCards()
    {
        FeaturedGrid.Children.Clear(); CatalogGrid.Children.Clear();
        var modsDirectory = GetModsDirectory();
        var installedCount = modsDirectory is not null && Directory.Exists(modsDirectory)
            ? Directory.GetFiles(modsDirectory, "*.pak", SearchOption.TopDirectoryOnly).Length
            : 0;
        InstalledModsCount.Text = installedCount.ToString();
        foreach (var mod in _mods)
        {
            FeaturedGrid.Children.Add(CreateModCard(mod, true));
            CatalogGrid.Children.Add(CreateModCard(mod, false));
        }
        EmptyState.Visibility = _mods.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Border CreateModCard(ModInfo mod, bool compact)
    {
        var outer = new Border { Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#15131F")), BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#30283C")), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(13), Padding = new Thickness(15), Margin = new Thickness(0, 0, 12, 12) };
        var stack = new StackPanel();
        var art = new Border { Height = compact ? 76 : 118, CornerRadius = new CornerRadius(9), Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(mod.Accent ?? "#713FC1")) };
        var artGrid = new Grid();
        artGrid.Children.Add(new TextBlock { Text = "✦", FontSize = compact ? 42 : 62, Foreground = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 15, 0) });
        artGrid.Children.Add(new TextBlock { Text = "BLACK RAVEN  /  SCUM", FontSize = 10, FontWeight = FontWeights.Bold, Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(13, 0, 0, 11) });
        art.Child = artGrid; stack.Children.Add(art);
        stack.Children.Add(new TextBlock { Text = mod.Category ?? "COMMUNITY", Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D96AE8")), FontSize = 9, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 13, 0, 5) });
        stack.Children.Add(new TextBlock { Text = mod.Name, FontSize = 16, FontWeight = FontWeights.Bold });
        stack.Children.Add(new TextBlock { Text = mod.Description, FontSize = 11, Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A49BAF")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 7, 0, 9), MinHeight = compact ? 0 : 38 });
        var footer = new DockPanel { Margin = new Thickness(0, 7, 0, 0) };
        footer.Children.Add(new TextBlock { Text = $"v{mod.Version}  ·  {mod.Files.Count} ФАЙЛ(А)", FontSize = 9, Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E879A")), VerticalAlignment = VerticalAlignment.Center });
        var action = new TextBlock { Text = "ОБЯЗАТЕЛЬНЫЙ МОД", Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D96AE8")), FontSize = 9, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(action, Dock.Right); footer.Children.Add(action); stack.Children.Add(footer);
        outer.Child = stack; return outer;
    }

    private void Navigate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string page) return;
        if (page == "Home") { ShowHome(); return; }
        HomePage.Visibility = Visibility.Collapsed; ContentPage.Visibility = Visibility.Visible;
        ContentTitle.Text = page switch { "Catalog" => "КАТАЛОГ МОДОВ", "Installed" => "МОИ МОДЫ", "Profiles" => "ПРОФИЛИ СБОРОК", "Downloads" => "ЗАГРУЗКИ", "News" => "НОВОСТИ СООБЩЕСТВА", "Settings" => "НАСТРОЙКИ ЛАУНЧЕРА", _ => "BLACK RAVEN" };
        PageCaption.Text = ContentTitle.Text;
        ContentSubtitle.Text = page switch { "Catalog" => "Официальный каталог BLACK RAVEN · обновляется автоматически", "Installed" => "Файлы, установленные в папку ~mods", "Profiles" => "Профили модов сообщества", "Downloads" => "Статус загрузок и установки", "News" => "Новости Black Raven Community", "Settings" => "Путь к игре и версия лаунчера", _ => "" };
        SearchBox.Visibility = page == "Catalog" ? Visibility.Visible : Visibility.Collapsed;
        CatalogGrid.Visibility = page == "Catalog" ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Collapsed;
        if (page == "Settings") ShowSettings();
        else if (page == "Catalog") { if (_mods.Count == 0) ShowInfo("Каталог пока пуст", "Нажми «Обновить всё», чтобы получить актуальный каталог BLACK RAVEN."); else RenderCards(); }
        else if (page == "Installed") ShowInstalled();
        else if (page == "Profiles") ShowInfo("Профили сборок", "Управление наборами модов добавим следующим этапом.");
        else if (page == "Downloads") ShowInfo("Загрузки", "Кнопка «Обновить всё» синхронизирует лаунчер и обязательные моды. Устаревшие файлы BLACK RAVEN удаляются автоматически.");
        else if (page == "News") ShowInfo("Новости Black Raven", "Лента сообщества подключается отдельно от каталога модов.");
    }

    private void ShowHome() { ContentPage.Visibility = Visibility.Collapsed; HomePage.Visibility = Visibility.Visible; PageCaption.Text = "ГЛАВНАЯ"; }

    private void ShowInfo(string title, string description)
    {
        CatalogGrid.Visibility = Visibility.Collapsed; SearchBox.Visibility = Visibility.Collapsed; EmptyState.Visibility = Visibility.Visible;
        EmptyState.Child = new StackPanel { Children = { new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.Bold }, new TextBlock { Text = description, Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A49BAF")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 9, 0, 0), FontSize = 12 } } };
    }

    private void ShowSettings()
    {
        CatalogGrid.Visibility = Visibility.Collapsed; SearchBox.Visibility = Visibility.Collapsed; EmptyState.Visibility = Visibility.Visible; EmptyState.Child = new StackPanel();
        var panel = (StackPanel)EmptyState.Child;
        panel.Children.Add(new TextBlock { Text = "ПАПКА ИГРЫ SCUM", FontSize = 12, FontWeight = FontWeights.Bold });
        panel.Children.Add(new TextBlock { Text = _gameExecutable ?? "Игра не найдена автоматически", Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A49BAF")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 9, 0, 10) });
        var choose = new Button { Content = "Найти SCUM.exe", HorizontalAlignment = HorizontalAlignment.Left }; choose.Click += ChooseGame_Click; panel.Children.Add(choose);
        panel.Children.Add(new TextBlock { Text = "КАТАЛОГ BLACK RAVEN", FontSize = 12, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 25, 0, 8) });
        panel.Children.Add(new TextBlock { Text = "Адрес каталога встроен в лаунчер. Игроку не нужно вводить ссылки: кнопка «Обновить всё» получает актуальный список, обновляет файлы и удаляет устаревшие моды BLACK RAVEN.", Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D7A6E5")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), FontSize = 11 });
        panel.Children.Add(new TextBlock { Text = "Папка модов игры: " + (GetModsDirectory() ?? "сначала выбери игру"), Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E879A")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 22, 0, 0), FontSize = 11 });
    }

    private async void SyncMods_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (!await CheckForLauncherUpdateAsync()) return;
        await SyncAllModsAsync(showResult: true);
    }

    private async Task<bool> SyncAllModsAsync(bool showResult)
    {
        if (_busy) return false;
        var target = GetModsDirectory();
        if (target is null) { if (showResult) MessageBox.Show("Сначала укажи расположение SCUM.exe в настройках.", "SCUM не найдена"); return false; }
        _busy = true;
        string? staging = null;
        DownloadProgressPanel.Visibility = Visibility.Visible;
        DownloadProgressBar.Value = 0;
        DownloadPercentText.Text = "0%";
        DownloadStatusText.Text = "ПОДГОТОВКА ЗАГРУЗКИ МОДОВ";
        try
        {
            var json = await Http.GetStringAsync(ManifestUrl);
            var manifest = JsonSerializer.Deserialize<ModManifest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (manifest is null || manifest.SchemaVersion != 1 || manifest.Mods is null) throw new InvalidDataException("Каталог BLACK RAVEN имеет неверный формат.");
            var requiredMods = manifest.Mods.Where(m => !string.IsNullOrWhiteSpace(m.Id) && !string.IsNullOrWhiteSpace(m.Name)).ToList();
            var allFiles = requiredMods.SelectMany(m => m.Files).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            var duplicateNames = requiredMods.SelectMany(m => m.Files).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Select(f => f.Sha256).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1).Select(g => g.Key).ToArray();
            if (duplicateNames.Length > 0) throw new InvalidDataException("В манифесте разные моды используют одинаковые имена файлов с разным содержимым: " + string.Join(", ", duplicateNames));
            foreach (var file in allFiles)
            {
                var name = file.Name;
                if (string.IsNullOrWhiteSpace(name) || Path.GetFileName(name) != name || !(name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sig", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("В каталоге обнаружено небезопасное имя PAK/SIG файла.");
                if (file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit)) throw new InvalidDataException("В каталоге указана неверная SHA-256 для " + file.Name);
                if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var fileUri) || fileUri.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("Для файла указана небезопасная HTTPS-ссылка: " + name);
            }
            Directory.CreateDirectory(target);
            var statePath = Path.Combine(target, ".blackraven-managed.json");
            ManagedModsState previousState;
            if (File.Exists(statePath))
            {
                previousState = JsonSerializer.Deserialize<ManagedModsState>(await File.ReadAllTextAsync(statePath)) ?? throw new InvalidDataException("Не удалось прочитать список файлов BLACK RAVEN. Удаление отменено.");
                foreach (var managedFile in previousState.Files)
                    if (string.IsNullOrWhiteSpace(managedFile.Name) || Path.GetFileName(managedFile.Name) != managedFile.Name || !(managedFile.Name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) || managedFile.Name.EndsWith(".sig", StringComparison.OrdinalIgnoreCase)))
                        throw new InvalidDataException("Список установленных файлов BLACK RAVEN повреждён. Удаление отменено.");
            }
            else
            {
                previousState = new ManagedModsState();
                var legacyNames = new[] { "OynlenCyberPunkKatana.pak", "pakchunk915-mebel-Craftables_P.pak" };
                foreach (var legacyName in legacyNames.Concat(allFiles.Select(f => f.Name)).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var legacyPath = Path.Combine(target, legacyName);
                    if (File.Exists(legacyPath)) previousState.Files.Add(new ManagedFileState { Name = legacyName });
                }
            }
            staging = Path.Combine(_dataDirectory, "staging", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging);
            long totalBytesDownloaded = 0;
            var completedFiles = 0;
            for (var fileIndex = 0; fileIndex < allFiles.Count; fileIndex++)
            {
                var file = allFiles[fileIndex];
                if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("Для файла указана небезопасная или неправильная HTTPS-ссылка.");
                var name = Path.GetFileName(file.Name);
                if (string.IsNullOrWhiteSpace(name) || name != file.Name || !(name.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".sig", StringComparison.OrdinalIgnoreCase))) throw new InvalidDataException("Разрешены только имена файлов .pak и .sig без путей к папкам.");
                var existing = Path.Combine(target, name);
                if (File.Exists(existing) && Convert.ToHexString(await HashFileAsync(existing)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    completedFiles++;
                    UpdateDownloadProgress(name, fileIndex, 1, allFiles.Count, totalBytesDownloaded, 0, "УЖЕ УСТАНОВЛЕН");
                    continue;
                }

                using var request = new HttpRequestMessage(HttpMethod.Get, uri);
                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                response.EnsureSuccessStatusCode();
                var expectedLength = response.Content.Headers.ContentLength;
                await using var input = await response.Content.ReadAsStreamAsync();
                await using var output = new FileStream(Path.Combine(staging, name), FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long fileBytesDownloaded = 0;
                var lastUiUpdate = Stopwatch.StartNew();
                int bytesRead;
                while ((bytesRead = await input.ReadAsync(buffer)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, bytesRead));
                    hasher.AppendData(buffer, 0, bytesRead);
                    fileBytesDownloaded += bytesRead;
                    totalBytesDownloaded += bytesRead;
                    if (lastUiUpdate.ElapsedMilliseconds >= 100)
                    {
                        var fileFraction = expectedLength is > 0 ? Math.Clamp((double)fileBytesDownloaded / expectedLength.Value, 0, 1) : 0;
                        UpdateDownloadProgress(name, fileIndex, fileFraction, allFiles.Count, totalBytesDownloaded, fileBytesDownloaded, "СКАЧИВАЕТСЯ");
                        lastUiUpdate.Restart();
                    }
                }
                var actualHash = Convert.ToHexString(hasher.GetHashAndReset());
                if (!actualHash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    File.Delete(Path.Combine(staging, name));
                    throw new InvalidDataException($"SHA-256 не совпадает для {name}. Файл не установлен.");
                }
                completedFiles++;
                UpdateDownloadProgress(name, fileIndex, 1, allFiles.Count, totalBytesDownloaded, fileBytesDownloaded, "ПРОВЕРЕНО");
            }
            var desiredNames = allFiles.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var managedNames = previousState.Files.Select(f => f.Name).Concat(allFiles.Select(f => f.Name)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var pendingState = new ManagedModsState { Files = managedNames.Select(name => new ManagedFileState { Name = name }).ToList() };
            await WriteManagedStateAsync(statePath, pendingState);
            foreach (var file in allFiles)
            {
                var name = Path.GetFileName(file.Name); var staged = Path.Combine(staging, name); var final = Path.Combine(target, name); var temp = final + ".brtmp";
                if (!File.Exists(staged)) continue;
                File.Copy(staged, temp, true);
                if (File.Exists(final))
                {
                    var existingHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(final)));
                    if (existingHash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) { File.Delete(temp); continue; }
                    File.Replace(temp, final, final + ".brbak", true);
                }
                else File.Move(temp, final);
            }
            foreach (var staleName in managedNames.Where(name => !desiredNames.Contains(name)))
            {
                var stalePath = Path.Combine(target, staleName);
                if (File.Exists(stalePath)) File.Delete(stalePath);
            }
            var finalState = new ManagedModsState { Files = allFiles.Select(f => new ManagedFileState { Name = f.Name, Sha256 = f.Sha256 }).ToList() };
            await WriteManagedStateAsync(statePath, finalState);
            Directory.Delete(staging, true); staging = null;
            _mods.Clear(); _mods.AddRange(requiredMods); RenderCards();
            DownloadStatusText.Text = "ЗАГРУЗКА ЗАВЕРШЕНА";
            DownloadPercentText.Text = "100%";
            DownloadProgressBar.Value = 100;
        DownloadDetailText.Text = $"Проверено и установлено файлов: {completedFiles} из {allFiles.Count}";
            return true;
        }
        catch (Exception ex) { if (showResult) MessageBox.Show("Не удалось синхронизировать обязательные моды:\n" + ex.Message, "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Error); return false; }
        finally { if (staging is not null && Directory.Exists(staging)) Directory.Delete(staging, true); _busy = false; DownloadProgressPanel.Visibility = Visibility.Collapsed; }
    }

    private static async Task<byte[]> HashFileAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await SHA256.HashDataAsync(stream);
    }

    private static async Task WriteManagedStateAsync(string path, ManagedModsState state)
    {
        var temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
        if (File.Exists(path)) File.Replace(temporary, path, null, true);
        else File.Move(temporary, path);
    }

    private void UpdateDownloadProgress(string fileName, int fileIndex, double fileFraction, int fileCount, long totalBytes, long currentFileBytes, string state)
    {
        var overall = Math.Clamp((fileIndex + fileFraction) / fileCount * 100, 0, 100);
        DownloadProgressBar.Value = overall;
        DownloadPercentText.Text = $"{overall:0}%";
        DownloadStatusText.Text = state == "СКАЧИВАЕТСЯ" ? $"СКАЧИВАЕТСЯ: {fileName}" : $"{state}: {fileName}";
        DownloadDetailText.Text = $"Файл {fileIndex + (fileFraction >= 1 ? 1 : 0)} из {fileCount}  ·  {FormatBytes(currentFileBytes)}  ·  Всего скачано: {FormatBytes(totalBytes)}";
    }

    private static string FormatBytes(long bytes) => bytes >= 1024 * 1024
        ? $"{bytes / 1024d / 1024d:0.0} МБ"
        : bytes >= 1024 ? $"{bytes / 1024d:0.0} КБ" : $"{bytes} Б";
    private void ShowInstalled()
    {
        var folder = GetModsDirectory();
        if (folder is null || !Directory.Exists(folder)) { ShowInfo("Папка ~mods пока не создана", "Она будет создана автоматически при первой установке мода."); return; }
        var files = Directory.GetFiles(folder, "*", SearchOption.TopDirectoryOnly).Where(f => f.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".sig", StringComparison.OrdinalIgnoreCase)).ToArray();
        ShowInfo($"Файлов в ~mods: {files.Length}", files.Length == 0 ? "Пока нет установленных файлов." : string.Join("\n", files.Select(Path.GetFileName)));
    }

    private void ChooseGame_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Выбери исполняемый файл SCUM", Filter = "SCUM.exe|SCUM.exe|Исполняемые файлы (*.exe)|*.exe", CheckFileExists = true };
        if (dialog.ShowDialog(this) != true) return;
        _gameExecutable = dialog.FileName; SaveSettings(); UpdateGameStatus(); ShowSettings();
    }

    private void SettingsQuick_Click(object sender, RoutedEventArgs e) => Navigate_Click(new Button { Tag = "Settings" }, e);
    private void OpenCatalog_Click(object sender, RoutedEventArgs e) => Navigate_Click(new Button { Tag = "Catalog" }, e);

    private async void Play_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_gameExecutable) || !File.Exists(_gameExecutable))
        { MessageBox.Show("Сначала выбери SCUM.exe в настройках.", "SCUM не найдена", MessageBoxButton.OK, MessageBoxImage.Information); Navigate_Click(new Button { Tag = "Settings" }, e); return; }
        try
        {
            if (!await SyncAllModsAsync(showResult: true)) return;
            var mods = GetModsDirectory(); if (mods is not null) Directory.CreateDirectory(mods);
            var start = new ProcessStartInfo(_gameExecutable) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(_gameExecutable)! };
            start.ArgumentList.Add("-fileopenlog");
            Process.Start(start);
        }
        catch (Exception ex) { MessageBox.Show("Не удалось запустить SCUM:\n" + ex.Message, "Ошибка запуска", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void Community_Click(object sender, RoutedEventArgs e) => CommunityLink_Click(sender, null!);
    private void CommunityLink_Click(object sender, MouseButtonEventArgs e) => Process.Start(new ProcessStartInfo("https://lolka.gg/ib9AaGu8r") { UseShellExecute = true });
    private void ModDetails_Click(object sender, RoutedEventArgs e) { }
    private void AddMod_Click(object sender, RoutedEventArgs e) => ShowInfo("Публикация модов", "Игрокам доступен только обязательный полный набор модов сервера.");
    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (CatalogGrid is null) return;
        var query = SearchBox.Text.Trim(); CatalogGrid.Children.Clear();
        foreach (var mod in _mods.Where(m => m.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || (m.Category ?? "").Contains(query, StringComparison.OrdinalIgnoreCase) || (m.Description ?? "").Contains(query, StringComparison.OrdinalIgnoreCase))) CatalogGrid.Children.Add(CreateModCard(mod, false));
        EmptyState.Visibility = CatalogGrid.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private sealed class LauncherSettings { public string? GameExecutable { get; set; } }
    private sealed class ManagedModsState { public List<ManagedFileState> Files { get; set; } = new(); }
    private sealed class ManagedFileState { public string Name { get; set; } = ""; public string? Sha256 { get; set; } }
    private sealed class ModManifest { public int SchemaVersion { get; set; } public List<ModInfo>? Mods { get; set; } }
    private sealed class ModInfo { public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string? Description { get; set; } public string? Category { get; set; } public string Version { get; set; } = "1.0.0"; public string? Accent { get; set; } public List<ModFile> Files { get; set; } = new(); }
    private sealed class ModFile { public string Name { get; set; } = ""; public string Url { get; set; } = ""; public string Sha256 { get; set; } = ""; }
}
