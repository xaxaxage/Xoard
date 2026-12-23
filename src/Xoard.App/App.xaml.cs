using Microsoft.UI.Xaml;
using System.Reflection;
using Xoard.Core.Shell;

namespace Xoard.App;

/// <summary>Точка входа приложения.</summary>
public partial class App : Application
{
    private MainWindow? window;
    private SingleInstance? instance;

    public App()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => CrashLog.Write("необработанное исключение", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write("исключение в фоновой задаче", e.Exception);
            e.SetObserved();
        };

        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            // Последний рубеж: пишем в журнал и показываем ошибку в окне, а не падаем молча
            CrashLog.Write("ошибка интерфейса", e.Exception);
            e.Handled = true;
            window?.ShowError($"Непредвиденная ошибка: {e.Exception.Message}");
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        // Одна копия: повторный запуск (например, из «Пуска», пока окно в трее) показывает уже открытую
        instance = SingleInstance.TryAcquire(InstanceName());
        if (instance is null)
        {
            Exit();
            return;
        }

        RunLog.Start();
        Xoard.Core.Diagnostics.Breadcrumbs.Sink = RunLog.Write;

        // Вылетел — Windows сама запустит снова, в трей (у тестовых копий с XOARD_DATA_DIR — нет: перезапуск
        // не унаследует их папку и запустил бы настоящую)
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("XOARD_DATA_DIR")))
            CrashRestart.Register();

        try
        {
            // Палитра и форма — до создания окна: на них ссылаются стили и элементы
            var config = new Xoard.Core.Config.ConfigStore(ViewModels.MainViewModel.ResolveDataPaths().SettingsPath).Load();
            Theme.ThemeManager.Install(Resources, config.Palette, Theme.ThemeManager.WindowsIsDark(), config.Shape);

            // --tray — автозапуск с Windows: сразу в трей, без окна
            var hidden = Environment.GetCommandLineArgs().Skip(1)
                .Any(a => string.Equals(a, Autostart.TrayArgument, StringComparison.OrdinalIgnoreCase));
            var w = new MainWindow(startHidden: hidden);
            window = w;
            instance.ActivationRequested += (_, _) => w.DispatcherQueue.TryEnqueue(w.ShowFromTray);
            if (!hidden)
                w.Activate();
        }
        catch (Exception ex)
        {
            CrashLog.Write("не удалось открыть окно", ex);
            throw;
        }
    }

    /// <summary>Имя «одной копии»: своё для проверок с XOARD_DATA_DIR, чтобы не мешать настоящей.</summary>
    private static string InstanceName()
    {
        var dataDir = Environment.GetEnvironmentVariable("XOARD_DATA_DIR");
        if (string.IsNullOrWhiteSpace(dataDir))
            return "Xoard.App";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(dataDir).ToUpperInvariant()));
        return "Xoard.App." + Convert.ToHexString(hash, 0, 8);
    }
}

/// <summary>Журнал сбоев: %LOCALAPPDATA%\Xoard\crash.log (или XOARD_DATA_DIR\crash.log).</summary>
internal static class CrashLog
{
    /// <summary>Папка журналов: %LOCALAPPDATA%\Xoard (или XOARD_DATA_DIR).</summary>
    public static string Folder
    {
        get
        {
            var dir = Environment.GetEnvironmentVariable("XOARD_DATA_DIR");
            return string.IsNullOrWhiteSpace(dir)
                ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Xoard")
                : dir;
        }
    }

    public static string Path => System.IO.Path.Combine(Folder, "crash.log");

    /// <summary>Записать заметку без исключения (например, «прошлый запуск оборвался» с хвостом журнала).</summary>
    public static void Note(string text)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.AppendAllText(Path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Журнал не важнее приложения
        }
    }

    public static void Write(string what, Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            File.AppendAllText(Path, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {what}: {ex}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (IOException)
        {
            // Журнал не важнее приложения
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Журнал событий звука (events.log рядом с crash.log, не больше ~512 КБ, прошлый — events.old.log) и метка
/// «программа работает»: если при запуске метка осталась от прошлого раза, тот запуск оборвался (вылет или
/// выключение Windows) — в crash.log уходит заметка с последними строками журнала.
/// </summary>
internal static class RunLog
{
    private const long MaxBytes = 512 * 1024;
    private const int TailLines = 40;
    private static readonly Lock Gate = new();

    private static string LogPath => System.IO.Path.Combine(CrashLog.Folder, "events.log");

    private static string MarkerPath => System.IO.Path.Combine(CrashLog.Folder, "running.flag");

    public static void Start()
    {
        try
        {
            Directory.CreateDirectory(CrashLog.Folder);
            if (File.Exists(MarkerPath))
            {
                var tail = File.Exists(LogPath) ? File.ReadLines(LogPath).TakeLast(TailLines) : [];
                CrashLog.Note("прошлый запуск оборвался без выхода (вылет или выключение Windows). Последние события:"
                              + Environment.NewLine + string.Join(Environment.NewLine, tail));
            }

            File.WriteAllText(MarkerPath, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Журнал не важнее приложения
        }

        var version = typeof(App).Assembly.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        Write($"запуск Xoard {version.Split('+')[0]}, процесс {Environment.ProcessId}");
    }

    /// <summary>Обычный выход: метка снимается.</summary>
    public static void CleanExit()
    {
        Write("выход");
        try
        {
            File.Delete(MarkerPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static void Write(string message)
    {
        lock (Gate)
        {
            try
            {
                var info = new FileInfo(LogPath);
                if (info.Exists && info.Length > MaxBytes)
                    File.Move(LogPath, System.IO.Path.Combine(CrashLog.Folder, "events.old.log"), overwrite: true);
                File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
