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
using System.Runtime.InteropServices;

namespace BlackRavenLauncher;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(15) };
    private static Mutex? _instanceMutex;
    private bool _ownsInstanceMutex;
    private const string CurrentVersion = "0.4.13";
    private const string AmenomaSpawnCommand = "#SpawnItem Amenoma_Kageuchi";
    private static readonly HashSet<ulong> AdministratorSteamIds = new()
    {
        76561199189463427UL,
        76561198822464473UL,
        76561199625617298UL
    };

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")]
    private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion data;
    }

    // INPUT contains a 32-byte union on x64 even when only keyboard events are used.
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort virtualKey;
        public ushort scanCode;
        public uint flags;
        public uint time;
        public IntPtr extraInfo;
    }

    private const uint InputKeyboard = 1;
    private const uint KeyeventKeyup = 0x0002;
    private const uint KeyeventUnicode = 0x0004;
    private const ushort VkReturn = 0x0D;
    private const ushort VkT = 0x54;
    private const string LatestReleaseApi = "https://api.github.com/repos/vitalyar300-dot/BlackRaven-Mods/releases/latest";
    private const string DefaultManifestUrl = "https://raw.githubusercontent.com/vitalyar300-dot/BlackRaven-Mods/main/manifest.json";
    private readonly string _dataDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlackRavenLauncher");
    private readonly List<ModInfo> _mods = new();
    private string? _gameExecutable;
    private string? _manifestUrl;
    private bool _busy;
    private bool _startupSyncDone;

    public MainWindow()
    {
        InitializeComponent();
        _instanceMutex = new Mutex(true, @"Local\BLACK_RAVEN_LAUNCHER_SINGLE_INSTANCE", out var createdNew);
        if (!createdNew)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            MessageBox.Show("BLACK RAVEN уже запущен. Найди открытое окно лаунчера на панели задач.", "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Information);
            Application.Current.Shutdown();
            return;
        }
        _ownsInstanceMutex = true;
        Closed += (_, _) =>
        {
            if (!_ownsInstanceMutex) return;
            _ownsInstanceMutex = false;
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
            _instanceMutex = null;
        };
        Directory.CreateDirectory(_dataDirectory);
        LoadSettings();
        _manifestUrl = DefaultManifestUrl;
        LauncherVersionLabel.Text = "ВЕРСИЯ  ·  " + CurrentVersion;
        if (string.IsNullOrWhiteSpace(_gameExecutable) || !File.Exists(_gameExecutable))
            _gameExecutable = FindScumExecutable();
        SaveSettings();
        UpdateGameStatus();
        RefreshAdministratorAccess();
        RenderCards();
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_startupSyncDone) return;
        _startupSyncDone = true;
        if (!await CheckForLauncherUpdateAsync()) return;
        _gameExecutable = !string.IsNullOrWhiteSpace(_gameExecutable) && File.Exists(_gameExecutable)
            ? _gameExecutable : FindScumExecutable();
        _manifestUrl = DefaultManifestUrl;
        SaveSettings();
        UpdateGameStatus();
        RefreshAdministratorAccess();
        if (!string.IsNullOrWhiteSpace(_gameExecutable))
            await SyncAllModsAsync(showResult: false);
    }

    private async Task<bool> CheckForLauncherUpdateAsync()
    {
        string? updatePath = null;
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
            updatePath = Path.Combine(updateDirectory, $"BLACK-RAVEN-{tag}-{Guid.NewGuid():N}.update.exe");
            using var downloadTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            using (var downloadResponse = await Http.GetAsync(exeAsset.GetProperty("browser_download_url").GetString(), HttpCompletionOption.ResponseHeadersRead, downloadTimeout.Token))
            {
                downloadResponse.EnsureSuccessStatusCode();
                await using var download = await downloadResponse.Content.ReadAsStreamAsync(downloadTimeout.Token);
                await using var output = new FileStream(updatePath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await download.CopyToAsync(output, downloadTimeout.Token);
                await output.FlushAsync(downloadTimeout.Token);
            }
            var actualHash = Convert.ToHexString(await HashFileAsync(updatePath));
            if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(updatePath);
                throw new InvalidDataException("Контрольная сумма EXE не совпала. Обновление отменено.");
            }
            StartVerifiedUpdater(updatePath, _dataDirectory);
            updatePath = null;
            return false;
        }
        catch (Exception ex)
        {
            if (updatePath is not null)
            {
                try { if (File.Exists(updatePath)) File.Delete(updatePath); } catch { }
            }
            try
            {
                Directory.CreateDirectory(_dataDirectory);
                File.AppendAllText(Path.Combine(_dataDirectory, "launcher-update.log"), $"[{DateTimeOffset.Now:O}] Update check/install failed for {CurrentVersion}: {ex}\r\n\r\n");
            }
            catch { }
            UpdateStatusText.Text = "ОШИБКА ОБНОВЛЕНИЯ";
            UpdateStatusText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D9C38A"));
            UpdateDetailText.Text = "Не удалось установить обновление. Подробности сохранены в launcher-update.log";
            return true;
        }
        finally
        {
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private static void StartVerifiedUpdater(string downloadedExe, string dataDirectory)
    {
        var targetExe = Environment.ProcessPath ?? throw new InvalidOperationException("Не удалось определить путь к лаунчеру.");
        var processId = Environment.ProcessId;
        var logPath = Path.Combine(dataDirectory, "launcher-update.log");
        var script = @"
$target = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__TARGET__'))
$download = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__DOWNLOAD__'))
$log = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('__LOG__'))
$parentPid = __PID__
function Write-UpdateLog([string]$message) {
    try { Add-Content -LiteralPath $log -Value ('[' + (Get-Date -Format o) + '] ' + $message) -Encoding UTF8 } catch { }
}
try {
    Write-UpdateLog ('Updater started. Target=' + $target)
    try { Wait-Process -Id $parentPid -Timeout 120 -ErrorAction Stop } catch { }
    if (Get-Process -Id $parentPid -ErrorAction SilentlyContinue) { throw 'Старый лаунчер не завершился за 120 секунд.' }
    if (-not (Test-Path -LiteralPath $download -PathType Leaf)) { throw 'Загруженный файл обновления не найден.' }
    $backup = $target + '.br-backup'
    if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Force -ErrorAction Stop }
    try { Move-Item -LiteralPath $target -Destination $backup -Force -ErrorAction Stop }
    catch [System.UnauthorizedAccessException] {
        if (-not $env:BR_LAUNCHER_UPDATE_ELEVATED) {
            $env:BR_LAUNCHER_UPDATE_ELEVATED = '1'
            Write-UpdateLog 'Access denied. Requesting administrator permission.'
            Start-Process -FilePath 'powershell.exe' -Verb RunAs -ArgumentList @('-NoProfile','-NonInteractive','-EncodedCommand','__ELEVATED_SCRIPT__')
            exit
        }
        throw
    }
    try {
        Move-Item -LiteralPath $download -Destination $target -Force -ErrorAction Stop
        Start-Process -FilePath $target
        Write-UpdateLog 'Update installed and new launcher started successfully.'
        Remove-Item -LiteralPath $backup -Force
    } catch {
        Write-UpdateLog ('Install failed: ' + $_.Exception.ToString())
        if (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target -Force }
        if (Test-Path -LiteralPath $backup) { Move-Item -LiteralPath $backup -Destination $target -Force -ErrorAction Stop }
        if (Test-Path -LiteralPath $target) { Start-Process -FilePath $target }
        Add-Type -AssemblyName PresentationFramework
        [System.Windows.MessageBox]::Show('Не удалось установить обновление. Запущена предыдущая версия. ' + $_.Exception.Message, 'BLACK RAVEN') | Out-Null
    }
} catch {
    Write-UpdateLog ('Updater failed: ' + $_.Exception.ToString())
    Add-Type -AssemblyName PresentationFramework
    [System.Windows.MessageBox]::Show('Не удалось обновить лаунчер: ' + $_.Exception.Message, 'BLACK RAVEN') | Out-Null
    if (Test-Path -LiteralPath $target) { Start-Process -FilePath $target }
}";
        script = script.Replace("__TARGET__", Convert.ToBase64String(Encoding.UTF8.GetBytes(targetExe)))
                       .Replace("__DOWNLOAD__", Convert.ToBase64String(Encoding.UTF8.GetBytes(downloadedExe)))
                       .Replace("__LOG__", Convert.ToBase64String(Encoding.UTF8.GetBytes(logPath)))
                       .Replace("__PID__", processId.ToString());
        var elevatedScript = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.Replace("__ELEVATED_SCRIPT__", "")));
        script = script.Replace("__ELEVATED_SCRIPT__", elevatedScript);
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        var start = new ProcessStartInfo("powershell.exe")
        {
            Arguments = "-NoProfile -NonInteractive -EncodedCommand " + encoded,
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
            _manifestUrl = DefaultManifestUrl;
        }
        catch { }
    }

    private void SaveSettings()
    {
        var settings = new LauncherSettings { GameExecutable = _gameExecutable, ManifestUrl = _manifestUrl };
        File.WriteAllText(Path.Combine(_dataDirectory, "settings.json"), JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string? FindScumExecutable()
    {
        var roots = new List<string>();
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                using var key = baseKey.OpenSubKey(@"Software\Valve\Steam");
                var steam = key?.GetValue("SteamPath") as string ?? key?.GetValue("InstallPath") as string;
                if (!string.IsNullOrWhiteSpace(steam)) AddSteamLibraryRoots(roots, steam);
            }
            catch { }
        }
        foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady))
        {
            AddSteamLibraryRoots(roots, Path.Combine(drive.RootDirectory.FullName, "SteamLibrary"));
            AddSteamLibraryRoots(roots, Path.Combine(drive.RootDirectory.FullName, "Program Files (x86)", "Steam"));
            AddSteamLibraryRoots(roots, Path.Combine(drive.RootDirectory.FullName, "Steam"));
        }
        foreach (var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var gameFolder in new[] { "SCUM", "SCUM Dedicated Server" })
            {
                var candidate = Path.Combine(root, gameFolder, "SCUM", "Binaries", "Win64", "SCUM.exe");
                if (File.Exists(candidate)) return candidate;
                candidate = Path.Combine(root, gameFolder, "Binaries", "Win64", "SCUM.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    private static void AddSteamLibraryRoots(List<string> roots, string steamRoot)
    {
        if (string.IsNullOrWhiteSpace(steamRoot)) return;
        steamRoot = steamRoot.Replace('/', Path.DirectorySeparatorChar);
        var steamApps = Path.Combine(steamRoot, "steamapps");
        if (Directory.Exists(Path.Combine(steamApps, "common"))) roots.Add(Path.Combine(steamApps, "common"));
        var libraryFile = Path.Combine(steamApps, "libraryfolders.vdf");
        if (!File.Exists(libraryFile)) return;
        try
        {
            var text = File.ReadAllText(libraryFile);
            foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(text, "\\\"path\\\"\\s+\\\"([^\\\"]+)\\\"", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                var libraryPath = match.Groups[1].Value.Replace("\\\\", "\\");
                var common = Path.Combine(libraryPath, "steamapps", "common");
                if (Directory.Exists(common)) roots.Add(common);
            }
        }
        catch { }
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

    private bool IsSafeModsDirectory(string target)
    {
        try
        {
            var fullTarget = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(fullTarget);
            var expected = GetModsDirectory();
            if (string.IsNullOrWhiteSpace(expected)
                || !string.Equals(fullTarget, Path.GetFullPath(expected).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
                || parent is null
                || !string.Equals(Path.GetFileName(fullTarget), "~mods", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFileName(parent), "Paks", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(_gameExecutable)
                || !File.Exists(_gameExecutable))
                return false;

            // Never follow a junction/symlink out of the selected game's Paks directory.
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0) return false;
            return !Directory.Exists(fullTarget)
                || (File.GetAttributes(fullTarget) & FileAttributes.ReparsePoint) == 0;
        }
        catch { return false; }
    }

    private static string[] GetModPayloadFiles(string directory)
    {
        if (!Directory.Exists(directory)) return Array.Empty<string>();
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var entry in Directory.EnumerateFileSystemEntries(current))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                else if (IsModPayload(entry)) files.Add(entry);
            }
        }
        return files.ToArray();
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
        RefreshAdministratorAccess();
        if (page == "Admins" && !IsCurrentUserAdministrator())
        {
            MessageBox.Show("Вкладка доступна только авторизованным администраторам Black Raven.", "Нет доступа", MessageBoxButton.OK, MessageBoxImage.Warning);
            ShowHome();
            return;
        }
        if (page == "Home") { ShowHome(); return; }
        HomePage.Visibility = Visibility.Collapsed; ContentPage.Visibility = Visibility.Visible;
        AdminPagePanel.Visibility = page == "Admins" ? Visibility.Visible : Visibility.Collapsed;
        ContentTitle.Text = page switch { "Catalog" => "КАТАЛОГ МОДОВ", "Installed" => "МОИ МОДЫ", "Profiles" => "ПРОФИЛИ СБОРОК", "Downloads" => "ЗАГРУЗКИ", "News" => "НОВОСТИ СООБЩЕСТВА", "Settings" => "НАСТРОЙКИ ЛАУНЧЕРА", "Admins" => "КОМАНДЫ АДМИНИСТРАТОРОВ", _ => "BLACK RAVEN" };
        PageCaption.Text = ContentTitle.Text;
        ContentSubtitle.Text = page switch { "Catalog" => "Моды скачиваются из доверенного HTTPS-каталога сообщества", "Installed" => "Файлы, установленные в папку ~mods", "Profiles" => "Профили модов сообщества", "Downloads" => "Статус загрузок и установки", "News" => "Новости Black Raven Community", "Settings" => "Путь к игре и адресу каталога модов", _ => "" };
        SearchBox.Visibility = page == "Catalog" ? Visibility.Visible : Visibility.Collapsed;
        CatalogGrid.Visibility = page == "Catalog" ? Visibility.Visible : Visibility.Collapsed;
        EmptyState.Visibility = Visibility.Collapsed;
        if (page == "Settings") ShowSettings();
        else if (page == "Catalog") { if (_mods.Count == 0) ShowInfo("Каталог пока пуст", "Укажи HTTPS-ссылку на manifest.json в настройках, затем нажми «Обновить каталог»."); else RenderCards(); }
        else if (page == "Installed") ShowInstalled();
        else if (page == "Profiles") ShowInfo("Профили сборок", "Управление наборами модов добавим следующим этапом.");
        else if (page == "Downloads") ShowInfo("Загрузки", "Лаунчер скачивает весь обязательный набор модов сервера. Установленные PAK/SIG сохраняются в ~mods и не удаляются при выходе из игры или лаунчера.");
        else if (page == "News") ShowInfo("Новости Black Raven", "Лента сообщества подключается отдельно от каталога модов.");
    }

    private static ulong? GetCurrentSteamId()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            var accountValue = key?.GetValue("ActiveUser");
            if (accountValue is null || !ulong.TryParse(Convert.ToString(accountValue, System.Globalization.CultureInfo.InvariantCulture), out var accountId)
                || accountId == 0 || accountId > uint.MaxValue)
                return null;

            // ActiveProcess does not consistently expose Universe or pid on every Steam client.
            // ActiveUser is the logged-in account ID; require Steam.exe to be running and
            // rely on the explicit allow-list below rather than hiding the tab on missing metadata.
            using var steamProcess = Process.GetProcessesByName("steam").FirstOrDefault();
            if (steamProcess is null || steamProcess.HasExited)
                return null;

            return 76561197960265728UL + accountId;
        }
        catch { return null; }
    }

    private static bool IsCurrentUserAdministrator()
    {
        var steamId = GetCurrentSteamId();
        return steamId.HasValue && AdministratorSteamIds.Contains(steamId.Value);
    }

    private void RefreshAdministratorAccess()
    {
        if (AdminNavButton is not null)
            AdminNavButton.Visibility = IsCurrentUserAdministrator() ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void SpawnAmenoma_Click(object sender, RoutedEventArgs e)
    {
        if (!IsCurrentUserAdministrator())
        {
            RefreshAdministratorAccess();
            ShowHome();
            MessageBox.Show("Steam аккаунт не входит в список администраторов.", "Нет доступа", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var game = Process.GetProcessesByName("SCUM").FirstOrDefault(p => p.MainWindowHandle != IntPtr.Zero);
        if (game is null)
        {
            MessageBox.Show("Сначала запусти SCUM и дождись появления игрового окна, затем нажми на катану ещё раз.", "SCUM не запущена", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            ShowWindowAsync(game.MainWindowHandle, 9); // SW_RESTORE
            if (!SetForegroundWindow(game.MainWindowHandle))
                throw new InvalidOperationException("Windows не разрешила переключиться на окно SCUM. Переключись в игру вручную и попробуй снова.");

            await Task.Delay(450);
            SendVirtualKey(VkT);
            await Task.Delay(350);
            SendUnicodeText(AmenomaSpawnCommand);
            SendVirtualKey(VkReturn);
            MessageBox.Show("Команда отправлена в игровой чат SCUM:\n\n" + AmenomaSpawnCommand, "BLACK RAVEN · Amenoma", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось отправить команду в SCUM:\n" + ex.Message, "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static void SendVirtualKey(ushort key)
    {
        var inputs = new[]
        {
            new INPUT { type = InputKeyboard, data = new InputUnion { keyboard = new KEYBDINPUT { virtualKey = key } } },
            new INPUT { type = InputKeyboard, data = new InputUnion { keyboard = new KEYBDINPUT { virtualKey = key, flags = KeyeventKeyup } } }
        };
        if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) != inputs.Length)
            throw new InvalidOperationException("Не удалось передать нажатие клавиши в SCUM.");
    }

    private static void SendUnicodeText(string value)
    {
        var inputs = new List<INPUT>(value.Length * 2);
        foreach (var character in value)
        {
            inputs.Add(new INPUT { type = InputKeyboard, data = new InputUnion { keyboard = new KEYBDINPUT { scanCode = character, flags = KeyeventUnicode } } });
            inputs.Add(new INPUT { type = InputKeyboard, data = new InputUnion { keyboard = new KEYBDINPUT { scanCode = character, flags = KeyeventUnicode | KeyeventKeyup } } });
        }
        if (inputs.Count > 0 && SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>()) != inputs.Count)
            throw new InvalidOperationException("Не удалось ввести текст команды в игровой чат.");
    }

    private void ShowHome() { AdminPagePanel.Visibility = Visibility.Collapsed; ContentPage.Visibility = Visibility.Collapsed; HomePage.Visibility = Visibility.Visible; PageCaption.Text = "ГЛАВНАЯ"; }

    private void ShowInfo(string title, string description)
    {
        CatalogGrid.Visibility = Visibility.Collapsed; SearchBox.Visibility = Visibility.Collapsed; EmptyState.Visibility = Visibility.Visible;
        EmptyState.Child = new StackPanel { Children = { new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.Bold }, new TextBlock { Text = description, Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A49BAF")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 9, 0, 0), FontSize = 12 } } };
    }

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        ShowInfo("Как запустить SCUM с модами", "1. Открой лаунчер.\n\n2. Нажми большую кнопку «Играть — всё подготовить».\n\n3. Дождись окончания проверки и загрузки. Ничего не закрывай во время установки.\n\n4. SCUM запустится автоматически.\n\nЕсли лаунчер попросит найти игру: открой «Настройки» → «Найти SCUM.exe» и выбери файл SCUM.exe в папке игры. Это нужно сделать только один раз.\n\nНе нажимай «Очистить папку модов», если не знаешь, зачем это нужно.");
        ContentTitle.Text = "ПОМОЩЬ";
        PageCaption.Text = ContentTitle.Text;
    }

    private void CreateDesktopShortcut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var executable = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(executable) || !File.Exists(executable))
                throw new FileNotFoundException("Не удалось определить файл лаунчера.");

            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var shortcutPath = Path.Combine(desktop, "BLACK RAVEN.lnk");
            var shellType = Type.GetTypeFromProgID("WScript.Shell")
                ?? throw new InvalidOperationException("Windows не смогла создать ярлык.");
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = executable;
            shortcut.WorkingDirectory = Path.GetDirectoryName(executable)!;
            shortcut.Description = "BLACK RAVEN — запуск SCUM и установка модов";
            shortcut.IconLocation = executable + ",0";
            shortcut.Save();
            MessageBox.Show("Готово! Ярлык BLACK RAVEN создан на рабочем столе с иконкой лаунчера.", "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось создать ярлык на рабочем столе:\n" + ex.Message, "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ShowSettings()
    {
        CatalogGrid.Visibility = Visibility.Collapsed; SearchBox.Visibility = Visibility.Collapsed; EmptyState.Visibility = Visibility.Visible; EmptyState.Child = new StackPanel();
        var panel = (StackPanel)EmptyState.Child;
        panel.Children.Add(new TextBlock { Text = "НАСТРОЙКА НУЖНА ТОЛЬКО ОДИН РАЗ", FontSize = 17, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 15) });
        panel.Children.Add(new TextBlock { Text = "Лаунчер сам находит SCUM и загружает обязательные моды. Обычно здесь ничего настраивать не требуется.", Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#C8BFD0")), TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0, 0, 0, 18) });
        panel.Children.Add(new TextBlock { Text = "ПАПКА ИГРЫ SCUM", FontSize = 12, FontWeight = FontWeights.Bold });
        panel.Children.Add(new TextBlock { Text = _gameExecutable ?? "Игра не найдена автоматически", Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A49BAF")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 9, 0, 10) });
        var choose = new Button { Content = "НАЙТИ ИГРУ SCUM", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(18, 13, 18, 13), FontSize = 13 }; choose.Click += ChooseGame_Click; panel.Children.Add(choose);
        panel.Children.Add(new TextBlock { Text = "КАТАЛОГ МОДОВ", FontSize = 12, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 25, 0, 8) });
        panel.Children.Add(new TextBlock { Text = "Обязательный каталог Black Raven подключён автоматически. Игроку не нужно вводить адрес или выбирать папки модов.", Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#A49BAF")), TextWrapping = TextWrapping.Wrap, FontSize = 12 });
        panel.Children.Add(new TextBlock { Text = "ЯРЛЫК НА РАБОЧЕМ СТОЛЕ", FontSize = 13, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 27, 0, 8) });
        panel.Children.Add(new TextBlock { Text = "Создай удобный ярлык с такой же иконкой, как у лаунчера.", Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#C8BFD0")), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 9) });
        var shortcut = new Button { Content = "СОЗДАТЬ ЯРЛЫК BLACK RAVEN", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(18, 13, 18, 13), FontSize = 13, Margin = new Thickness(0, 0, 0, 5) }; shortcut.Click += CreateDesktopShortcut_Click; panel.Children.Add(shortcut);
        panel.Children.Add(new TextBlock { Text = "ДОПОЛНИТЕЛЬНЫЕ ДЕЙСТВИЯ", FontSize = 13, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 25, 0, 8) });
        panel.Children.Add(new TextBlock { Text = "Удалить установленные моды можно отдельной кнопкой на главном экране. Перед удалением лаунчер покажет список файлов; они сохраняются в резервной папке.", Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#D7A6E5")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), FontSize = 12 });
        var clean = new Button { Content = "УДАЛИТЬ МОДЫ SCUM", HorizontalAlignment = HorizontalAlignment.Left, Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#39202A")), BorderBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8A405B")), Padding = new Thickness(18, 13, 18, 13), FontSize = 12 }; clean.Click += CleanScum_Click; panel.Children.Add(clean);
        panel.Children.Add(new TextBlock { Text = "Папка модов игры: " + (GetModsDirectory() ?? "сначала выбери игру"), Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#8E879A")), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 22, 0, 0), FontSize = 11 });
    }

    private async void SaveCatalog_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: TextBox box }) return;
        if (!Uri.TryCreate(box.Text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        { MessageBox.Show("Укажи корректную HTTPS-ссылку на manifest.json.", "Адрес каталога", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        _manifestUrl = uri.ToString(); SaveSettings(); await RefreshCatalogAsync(); await SyncAllModsAsync(showResult: true);
    }

    private async Task RefreshCatalogAsync()
    {
        if (string.IsNullOrWhiteSpace(_manifestUrl)) { ShowInfo("Каталог не настроен", "Добавь HTTPS-ссылку на manifest.json в настройках."); return; }
        try
        {
            var json = await Http.GetStringAsync(_manifestUrl);
            var manifest = JsonSerializer.Deserialize<ModManifest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            _mods.Clear(); if (manifest?.Mods is not null) _mods.AddRange(manifest.Mods.Where(m => !string.IsNullOrWhiteSpace(m.Id) && !string.IsNullOrWhiteSpace(m.Name)));
            HomePage.Visibility = Visibility.Collapsed; ContentPage.Visibility = Visibility.Visible;
            SearchBox.Visibility = Visibility.Visible; CatalogGrid.Visibility = Visibility.Visible;
            RenderCards(); ContentTitle.Text = "КАТАЛОГ МОДОВ"; PageCaption.Text = ContentTitle.Text; ContentSubtitle.Text = $"Загружено модификаций: {_mods.Count}";
            EmptyState.Visibility = _mods.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (_mods.Count == 0) ShowInfo("Каталог пуст", "В manifest.json пока нет опубликованных модов.");
        }
        catch (Exception ex) { MessageBox.Show("Не удалось загрузить каталог:\n" + ex.Message, "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private async void SyncMods_Click(object sender, RoutedEventArgs e) => await SyncAllModsAsync(showResult: true);

    private void CleanScum_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        if (Process.GetProcessesByName("SCUM").Length > 0)
        {
            MessageBox.Show("Закрой SCUM перед очисткой файлов модов.", "SCUM запущена", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var target = GetModsDirectory();
        if (target is null)
        {
            MessageBox.Show("Сначала укажи расположение SCUM.exe в настройках.", "SCUM не найдена", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!IsSafeModsDirectory(target))
        {
            MessageBox.Show("Путь папки модов не прошёл проверку безопасности. Очистка отменена.", "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        string[] files;
        try { files = GetModPayloadFiles(target); }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось просканировать папку модов:\n" + ex.Message, "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (files.Length == 0)
        {
            MessageBox.Show("Папка модов уже чистая. Сторонних PAK/SIG не найдено.", "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var answer = MessageBox.Show(
            $"Найдено файлов модов: {files.Length} (PAK/SIG/UCAS/UTOC), включая вложенные папки ~mods. Они будут перемещены в резервную папку, чтобы ты мог восстановить их позже. Штатные файлы SCUM останутся без изменений. Продолжить?",
            "Очистка модов SCUM", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        _busy = true;
        var moved = new List<(string Original, string Backup)>();
        try
        {
            var quarantine = Path.Combine(_dataDirectory, "Quarantine", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            Directory.CreateDirectory(quarantine);
            foreach (var file in files)
            {
                var relative = Path.GetRelativePath(target, file);
                var destination = Path.Combine(quarantine, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Move(file, destination);
                moved.Add((file, destination));
            }
            RemoveEmptyDirectories(target);
            RenderCards();
            MessageBox.Show($"Готово. Убрано файлов: {files.Length}.\nРезервная копия: {quarantine}\n\nТеперь можно запускать SCUM и подключаться к серверам без модов.", "SCUM очищена", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            var restoreErrors = new List<string>();
            foreach (var item in moved.AsEnumerable().Reverse())
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Original)!);
                    if (File.Exists(item.Backup)) File.Move(item.Backup, item.Original, true);
                }
                catch (Exception restoreError) { restoreErrors.Add(restoreError.Message); }
            }
            var detail = restoreErrors.Count == 0 ? "Исходные файлы восстановлены." : "Некоторые файлы не удалось вернуть автоматически: " + string.Join("; ", restoreErrors);
            MessageBox.Show("Очистка прервана:\n" + ex.Message + "\n" + detail, "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { _busy = false; }
    }

    private static bool IsModPayload(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".pak", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".sig", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ucas", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".utoc", StringComparison.OrdinalIgnoreCase);
    }

    private static void RemoveEmptyDirectories(string root)
    {
        if (!Directory.Exists(root)) return;
        var directories = new List<string>();
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            foreach (var directory in Directory.EnumerateDirectories(current))
            {
                try
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                    directories.Add(directory);
                    pending.Push(directory);
                }
                catch { }
            }
        }
        foreach (var directory in directories.OrderByDescending(path => path.Length))
            try { if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory); } catch { }
    }

    private async Task<bool> SyncAllModsAsync(bool showResult)
    {
        if (_busy) return false;
        if (Process.GetProcessesByName("SCUM").Length > 0)
        {
            if (showResult) MessageBox.Show("Закрой SCUM перед обновлением или очисткой модов. После этого нажми «Обновить моды» ещё раз.", "SCUM запущена", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (string.IsNullOrWhiteSpace(_manifestUrl)) _manifestUrl = DefaultManifestUrl;
        var target = GetModsDirectory();
        if (target is null) { if (showResult) MessageBox.Show("Сначала укажи расположение SCUM.exe в настройках.", "SCUM не найдена"); return false; }
        _busy = true;
        string? staging = null;
        var quarantinedFiles = new List<(string Original, string Backup)>();
        var installedFiles = new List<(string Path, string? Backup)>();
        DownloadProgressPanel.Visibility = Visibility.Visible;
        DownloadProgressBar.Value = 0;
        DownloadPercentText.Text = "0%";
        DownloadStatusText.Text = "ПОДГОТОВКА ЗАГРУЗКИ МОДОВ";
        try
        {
            var json = await Http.GetStringAsync(_manifestUrl);
            var manifest = JsonSerializer.Deserialize<ModManifest>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (manifest?.SchemaVersion != 1 || manifest.Mods is null)
                throw new InvalidDataException("Формат manifest.json не поддерживается. Ожидается schemaVersion = 1.");
            var requiredMods = manifest.Mods;
            if (requiredMods.Count == 0) throw new InvalidDataException("Общий каталог пуст. Пока в manifest.json нет опубликованных обязательных модов.");
            if (requiredMods.Any(m => m is null || string.IsNullOrWhiteSpace(m.Id) || string.IsNullOrWhiteSpace(m.Name) || m.Files is null || m.Files.Count == 0 || m.Files.Any(f => f is null)))
                throw new InvalidDataException("В каталоге есть мод без ID, названия или файлов.");
            if (requiredMods.GroupBy(m => m.Id, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
                throw new InvalidDataException("В каталоге обнаружены повторяющиеся ID модов.");
            var allFiles = requiredMods.SelectMany(m => m.Files).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
            if (allFiles.Count == 0) throw new InvalidDataException("В обязательном каталоге нет файлов PAK/SIG.");
            var duplicateNames = requiredMods.SelectMany(m => m.Files).GroupBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Select(f => f.Sha256).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1).Select(g => g.Key).ToArray();
            if (duplicateNames.Length > 0) throw new InvalidDataException("В манифесте разные моды используют одинаковые имена файлов с разным содержимым: " + string.Join(", ", duplicateNames));
            foreach (var file in allFiles)
            {
                if (string.IsNullOrWhiteSpace(file.Sha256) || file.Sha256.Length != 64 || !file.Sha256.All(Uri.IsHexDigit))
                    throw new InvalidDataException($"Для файла {file.Name} указана неправильная SHA-256 контрольная сумма.");
                if (file.Size < 0) throw new InvalidDataException($"Для файла {file.Name} указан неправильный размер.");
                if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var fileUri) || fileUri.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException($"Для файла {file.Name} указана небезопасная или неправильная HTTPS-ссылка.");
                var safeName = Path.GetFileName(file.Name);
                if (string.IsNullOrWhiteSpace(safeName) || safeName != file.Name || !IsModPayload(safeName))
                    throw new InvalidDataException("Разрешены только имена файлов .pak, .sig, .ucas и .utoc без путей к папкам.");
            }
            if (!IsSafeModsDirectory(target)) throw new InvalidDataException("Путь папки ~mods не прошёл проверку безопасности.");
            Directory.CreateDirectory(target);
            staging = Path.Combine(_dataDirectory, "staging", Guid.NewGuid().ToString("N")); Directory.CreateDirectory(staging);
            long totalBytesDownloaded = 0;
            var completedFiles = 0;
            var fileProgress = new double[allFiles.Count];
            var filesToDownload = new List<(ModFile File, int Index)>();
            for (var fileIndex = 0; fileIndex < allFiles.Count; fileIndex++)
            {
                var file = allFiles[fileIndex];
                if (!Uri.TryCreate(file.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("Для файла указана небезопасная или неправильная HTTPS-ссылка.");
                var name = Path.GetFileName(file.Name);
                if (string.IsNullOrWhiteSpace(name) || name != file.Name || !IsModPayload(name)) throw new InvalidDataException("Разрешены только имена файлов .pak, .sig, .ucas и .utoc без путей к папкам.");
                var existing = Path.Combine(target, name);
                if (File.Exists(existing) && Convert.ToHexString(await HashFileAsync(existing)).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    completedFiles++;
                    fileProgress[fileIndex] = 1;
                    continue;
                }
                filesToDownload.Add((file, fileIndex));
            }

            UpdateParallelDownloadProgress(fileProgress, allFiles.Count, totalBytesDownloaded, completedFiles, "ПОДГОТОВКА ЗАГРУЗКИ");
            using (var downloadSlots = new SemaphoreSlim(3, 3))
            {
                var downloadTasks = filesToDownload.Select(async item =>
                {
                    await downloadSlots.WaitAsync();
                    try
                    {
                        await DownloadModFileAsync(item.File, item.Index, allFiles.Count, staging, fileProgress,
                            () => Interlocked.Read(ref totalBytesDownloaded), bytes => Interlocked.Add(ref totalBytesDownloaded, bytes),
                            () => Interlocked.Increment(ref completedFiles), () => Volatile.Read(ref completedFiles));
                    }
                    finally { downloadSlots.Release(); }
                });
                await Task.WhenAll(downloadTasks);
            }
            foreach (var file in allFiles)
            {
                var name = Path.GetFileName(file.Name); var staged = Path.Combine(staging, name); var final = Path.Combine(target, name); var temp = final + ".brtmp";
                if (!File.Exists(staged)) continue;
                File.Copy(staged, temp, true);
                if (File.Exists(final))
                {
                    var existingHash = Convert.ToHexString(await HashFileAsync(final));
                    if (existingHash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase)) { File.Delete(temp); continue; }
                    var previous = final + ".brbak";
                    File.Replace(temp, final, previous, true);
                    installedFiles.Add((final, previous));
                    var previousQuarantine = Path.Combine(_dataDirectory, "Quarantine", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"), name);
                    Directory.CreateDirectory(Path.GetDirectoryName(previousQuarantine)!);
                    File.Move(previous, previousQuarantine, true);
                    installedFiles[^1] = (final, previousQuarantine);
                }
                else
                {
                    File.Move(temp, final);
                    installedFiles.Add((final, null));
                }
            }
            // Only manage payloads inside the dedicated ~mods directory. Never touch stock Paks.
            if (!IsSafeModsDirectory(target)) throw new InvalidDataException("Путь папки ~mods не прошёл проверку безопасности.");
            var expectedNames = allFiles.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var quarantine = Path.Combine(_dataDirectory, "Quarantine", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            var movedToQuarantine = 0;
            foreach (var installedFile in GetModPayloadFiles(target))
            {
                if (!IsModPayload(installedFile) || expectedNames.Contains(Path.GetFileName(installedFile))) continue;
                Directory.CreateDirectory(quarantine);
                var destination = Path.Combine(quarantine, Path.GetRelativePath(target, installedFile));
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination)) destination = Path.Combine(quarantine, Guid.NewGuid().ToString("N") + "_" + Path.GetFileName(installedFile));
                File.Move(installedFile, destination);
                quarantinedFiles.Add((installedFile, destination));
                movedToQuarantine++;
            }
            RemoveEmptyDirectories(target);
            Directory.Delete(staging, true); staging = null;
            _mods.Clear(); _mods.AddRange(requiredMods); RenderCards();
            DownloadStatusText.Text = "ЗАГРУЗКА ЗАВЕРШЕНА";
            DownloadPercentText.Text = "100%";
            DownloadProgressBar.Value = 100;
            DownloadDetailText.Text = $"Проверено файлов: {completedFiles} из {allFiles.Count} · чужих/старых убрано: {movedToQuarantine}";
            return true;
        }
        catch (Exception ex)
        {
            try { File.AppendAllText(Path.Combine(_dataDirectory, "launcher-errors.log"), $"[{DateTimeOffset.Now:O}] Mod synchronization failed: {ex}\r\n\r\n"); } catch { }
            var restoreErrors = new List<string>();
            foreach (var item in installedFiles.AsEnumerable().Reverse())
            {
                try
                {
                    if (item.Backup is not null && File.Exists(item.Backup))
                    {
                        if (File.Exists(item.Path)) File.Delete(item.Path);
                        Directory.CreateDirectory(Path.GetDirectoryName(item.Path)!);
                        File.Move(item.Backup, item.Path, true);
                    }
                    else if (File.Exists(item.Path)) File.Delete(item.Path);
                }
                catch (Exception restoreError) { restoreErrors.Add($"{Path.GetFileName(item.Path)}: {restoreError.Message}"); }
            }
            foreach (var item in quarantinedFiles.AsEnumerable().Reverse())
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.Original)!);
                    if (File.Exists(item.Backup) && !File.Exists(item.Original)) File.Move(item.Backup, item.Original);
                }
                catch (Exception restoreError) { restoreErrors.Add(restoreError.Message); }
            }
            var detail = restoreErrors.Count == 0 ? "Исходные файлы восстановлены." : "Не все файлы удалось вернуть автоматически: " + string.Join("; ", restoreErrors);
            if (showResult) MessageBox.Show("Не удалось синхронизировать обязательные моды:\n" + ex.Message + "\n" + detail, "BLACK RAVEN", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            try { if (staging is not null && Directory.Exists(staging)) Directory.Delete(staging, true); }
            catch (Exception cleanupError)
            {
                try { File.AppendAllText(Path.Combine(_dataDirectory, "launcher-errors.log"), $"[{DateTimeOffset.Now:O}] Staging cleanup failed: {cleanupError}\r\n\r\n"); } catch { }
            }
            _busy = false;
            DownloadProgressPanel.Visibility = Visibility.Collapsed;
        }
    }

    private static async Task<byte[]> HashFileAsync(string path)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await SHA256.HashDataAsync(stream);
    }

    private async Task DownloadModFileAsync(ModFile file, int fileIndex, int fileCount, string staging,
        double[] fileProgress, Func<long> getTotalBytes, Action<long> addTotalBytes, Func<int> markCompleted, Func<int> getCompletedFiles)
    {
        var name = Path.GetFileName(file.Name);
        Exception? lastError = null;
        var sources = new List<Func<CancellationToken, Task<string>>>();
        if (file.Size > 0) sources.Add(token => GetLfsDownloadUrlAsync(file, token));
        sources.Add(_ => Task.FromResult(file.Url));
        foreach (var getUrl in sources)
        {
            for (var attempt = 1; attempt <= 2; attempt++)
            {
                var stagedPath = Path.Combine(staging, name);
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                    var downloadUrl = await getUrl(timeout.Token);
                    using var request = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
                    using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    response.EnsureSuccessStatusCode();
                    var expectedLength = response.Content.Headers.ContentLength;
                    await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                    await using var output = new FileStream(stagedPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[128 * 1024];
                    long fileBytesDownloaded = 0;
                    var lastUiUpdate = Stopwatch.StartNew();
                    int bytesRead;
                    while ((bytesRead = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), timeout.Token)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, bytesRead), timeout.Token);
                        hasher.AppendData(buffer, 0, bytesRead);
                        fileBytesDownloaded += bytesRead;
                        addTotalBytes(bytesRead);
                        if (lastUiUpdate.ElapsedMilliseconds >= 150)
                        {
                            fileProgress[fileIndex] = expectedLength is > 0 ? Math.Clamp((double)fileBytesDownloaded / expectedLength.Value, 0, 0.99) : 0;
                            UpdateParallelDownloadProgress(fileProgress, fileCount, getTotalBytes(), getCompletedFiles(), "СКАЧИВАЕТСЯ: " + name, fileBytesDownloaded);
                            lastUiUpdate.Restart();
                        }
                    }
                    await output.FlushAsync(timeout.Token);
                    var actualHash = Convert.ToHexString(hasher.GetHashAndReset());
                    if (!actualHash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException($"SHA-256 не совпадает для {name}. Полученный файл удалён.");

                    fileProgress[fileIndex] = 1;
                    var completed = markCompleted();
                    UpdateParallelDownloadProgress(fileProgress, fileCount, getTotalBytes(), completed, "ПРОВЕРЕНО: " + name, fileBytesDownloaded);
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    try { if (File.Exists(stagedPath)) File.Delete(stagedPath); } catch { }
                    if (!IsRetryableDownloadError(ex) || attempt == 2) break;
                    await Task.Delay(TimeSpan.FromSeconds(attempt));
                }
            }
        }
        throw new IOException($"Не удалось скачать {name} через Git LFS и резервную ссылку.", lastError);
    }

    private static async Task<string> GetLfsDownloadUrlAsync(ModFile file, CancellationToken cancellationToken)
    {
        var repository = "https://github.com/vitalyar300-dot/BlackRaven-Mods.git/info/lfs/objects/batch";
        using var request = new HttpRequestMessage(HttpMethod.Post, repository);
        request.Headers.Accept.ParseAdd("application/vnd.git-lfs+json");
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            operation = "download",
            transfers = new[] { "basic" },
            hash_algo = "sha256",
            objects = new[] { new { oid = file.Sha256.ToLowerInvariant(), size = file.Size } }
        }), Encoding.UTF8, "application/vnd.git-lfs+json");
        using var response = await Http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var objects = document.RootElement.GetProperty("objects");
        if (objects.GetArrayLength() != 1) throw new InvalidDataException("Git LFS не вернул объект для загрузки.");
        var item = objects[0];
        if (item.TryGetProperty("error", out var error))
            throw new HttpRequestException("Git LFS: " + error.GetProperty("message").GetString());
        var url = item.GetProperty("actions").GetProperty("download").GetProperty("href").GetString();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var downloadUri) || downloadUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidDataException("Git LFS вернул неправильную ссылку загрузки.");
        return downloadUri.AbsoluteUri;
    }

    private static bool IsRetryableDownloadError(Exception error) => error switch
    {
        HttpRequestException httpError => httpError.StatusCode is null ||
            httpError.StatusCode == System.Net.HttpStatusCode.RequestTimeout ||
            httpError.StatusCode == System.Net.HttpStatusCode.TooManyRequests ||
            (int)httpError.StatusCode >= 500,
        IOException => true,
        InvalidDataException => true,
        TaskCanceledException => true,
        _ => false
    };

    private void UpdateParallelDownloadProgress(double[] fileProgress, int fileCount, long totalBytes, int completedFiles, string state, long currentFileBytes = 0)
    {
        var fraction = fileProgress.Length == 0 ? 0 : fileProgress.Average();
        var overall = Math.Clamp(fraction * 100, 0, 100);
        DownloadProgressBar.Value = overall;
        DownloadPercentText.Text = $"{overall:0}%";
        DownloadStatusText.Text = state;
        DownloadDetailText.Text = $"Проверено файлов: {completedFiles} из {fileCount}  ·  Текущий файл: {FormatBytes(currentFileBytes)}  ·  Всего скачано: {FormatBytes(totalBytes)}  ·  Одновременно: до 3";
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
        RefreshAdministratorAccess();
        if (string.IsNullOrWhiteSpace(_gameExecutable) || !File.Exists(_gameExecutable))
            _gameExecutable = FindScumExecutable();
        if (string.IsNullOrWhiteSpace(_gameExecutable) || !File.Exists(_gameExecutable))
        { MessageBox.Show("Не удалось автоматически найти установленную игру SCUM. Проверь, что игра установлена через Steam.", "SCUM не найдена", MessageBoxButton.OK, MessageBoxImage.Information); UpdateGameStatus(); return; }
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

    private sealed class LauncherSettings { public string? GameExecutable { get; set; } public string? ManifestUrl { get; set; } }
    private sealed class ModManifest { public int SchemaVersion { get; set; } public List<ModInfo>? Mods { get; set; } }
    private sealed class ModInfo { public string Id { get; set; } = ""; public string Name { get; set; } = ""; public string? Description { get; set; } public string? Category { get; set; } public string Version { get; set; } = "1.0.0"; public string? Accent { get; set; } public List<ModFile> Files { get; set; } = new(); }
    private sealed class ModFile { public string Name { get; set; } = ""; public string Url { get; set; } = ""; public string Sha256 { get; set; } = ""; public long Size { get; set; } }
}
