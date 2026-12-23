using System.Runtime.InteropServices;

namespace Xoard.Core.Shell;

/// <summary>
/// Перезапуск после вылета: Windows (WER) сама снова запускает Xoard — тихо, сразу в трей
/// (<see cref="Autostart.TrayArgument"/>), чтобы окно не выскочило поверх игры, а клавиши заработали снова.
/// Срабатывает, если программа проработала хотя бы минуту; после обновления и перезагрузки — нет.
/// </summary>
public static partial class CrashRestart
{
    private const uint RestartNoPatch = 4;
    private const uint RestartNoReboot = 8;

    /// <summary>Попросить Windows перезапускать Xoard после вылета или зависания.</summary>
    public static bool Register()
    {
        try
        {
            return RegisterApplicationRestart(Autostart.TrayArgument, RestartNoPatch | RestartNoReboot) == 0;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string? commandLine, uint flags);
}
