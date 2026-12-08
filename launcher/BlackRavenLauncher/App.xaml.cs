using System.Configuration;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Windows;

namespace BlackRavenLauncher;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length > 0 && string.Equals(e.Args[0], "--apply-update", StringComparison.Ordinal))
        {
            ApplyUpdate(e.Args);
            Shutdown();
            return;
        }

        MainWindow = new MainWindow();
        MainWindow.Show();
    }

    private static void ApplyUpdate(string[] args)
    {
        string? stagedPath = null;
        string? targetPath = null;
        try
        {
            if (args.Length != 5 || !int.TryParse(args[1], out var parentProcessId) || parentProcessId <= 0)
                throw new ArgumentException("Параметры обновления имеют неверный формат.");

            targetPath = Path.GetFullPath(args[2]);
            var downloadedPath = Path.GetFullPath(args[3]);
            var expectedHash = args[4];
            var helperPath = Environment.ProcessPath ?? throw new InvalidOperationException("Не удалось определить путь помощника обновления.");

            if (!File.Exists(targetPath) || !File.Exists(downloadedPath))
                throw new FileNotFoundException("Не найден лаунчер или загруженное обновление.");
            if (!string.Equals(downloadedPath, helperPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Файл помощника не совпадает с проверенным обновлением.");
            if (string.Equals(targetPath, downloadedPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Путь обновления совпадает с установленным лаунчером.");

            using (var parent = TryGetProcess(parentProcessId))
            {
                if (parent is not null && !parent.WaitForExit(120_000))
                    throw new TimeoutException("Предыдущая версия лаунчера не завершилась за 120 секунд.");
            }

            using (var stream = File.OpenRead(downloadedPath))
            {
                var actualHash = Convert.ToHexString(SHA256.HashData(stream));
                if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Контрольная сумма обновления не совпала. Установка отменена.");
            }

            stagedPath = targetPath + ".update";
            if (File.Exists(stagedPath)) File.Delete(stagedPath);
            File.Copy(downloadedPath, stagedPath, overwrite: false);

            // Replace the old executable atomically. No .br-backup file is created.
            File.Replace(stagedPath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
            stagedPath = null;

            Process.Start(new ProcessStartInfo(targetPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("Не удалось установить обновление. Предыдущая версия сохранена, если замена не состоялась.\n\n" + ex.Message,
                "BLACK RAVEN — обновление", MessageBoxButton.OK, MessageBoxImage.Warning);
            if (!string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath))
            {
                try { Process.Start(new ProcessStartInfo(targetPath) { UseShellExecute = true }); }
                catch { }
            }
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(stagedPath))
            {
                try { if (File.Exists(stagedPath)) File.Delete(stagedPath); }
                catch { }
            }
        }
    }

    private static Process? TryGetProcess(int processId)
    {
        try { return Process.GetProcessById(processId); }
        catch (ArgumentException) { return null; }
    }
}

