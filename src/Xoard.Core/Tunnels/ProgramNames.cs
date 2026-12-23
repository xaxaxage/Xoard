using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Xoard.Core.Tunnels;

/// <summary>Понятное имя программы: из описания exe («Google Chrome»), а если его нет — имя файла.</summary>
internal static partial class ProgramNames
{
    private const int MaxLength = 32;
    private const uint QueryLimitedInformation = 0x1000;

    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WhatsApp.Root"] = "WhatsApp",
        ["ms-teams"] = "Teams",
        ["ts3client_win64"] = "TeamSpeak",
    };

    public static string For(string key, int pid)
    {
        if (Known.TryGetValue(key, out var name))
            return name;
        return Choose(key, Description(pid));
    }

    /// <summary>Описание, если оно короткое и осмысленное, иначе имя файла.</summary>
    public static string Choose(string key, string? description)
    {
        var text = description?.Trim();
        return string.IsNullOrEmpty(text) || text.Length > MaxLength ? key : text;
    }

    private static unsafe string? Description(int pid)
    {
        var process = OpenProcess(QueryLimitedInformation, false, (uint)pid);
        if (process == IntPtr.Zero)
            return null;
        try
        {
            const int Capacity = 1024;
            var buffer = stackalloc char[Capacity];
            uint length = Capacity;
            if (!QueryFullProcessImageName(process, 0, buffer, ref length))
                return null;
            return FileVersionInfo.GetVersionInfo(new string(buffer, 0, (int)length)).FileDescription;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [LibraryImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(IntPtr process, uint flags, char* name, ref uint size);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
