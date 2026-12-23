using Xoard.Core.Recording;
using Xoard.Core.Shell;

namespace Xoard.Core.Tunnels;

/// <summary>Программа со звуком: ключ (имя exe без расширения), процессы со звуком и играет ли она сейчас.</summary>
internal sealed record FoundProgram(string Key, int MainPid, IReadOnlyList<int> SoundPids, bool Active);

/// <summary>
/// Какие программы можно соединить с Discord и чьи процессы для этого захватывать. Чистые функции от
/// снимка процессов — проверяются тестами.
/// </summary>
internal static class ProgramFinder
{
    private const int MaxDepth = 64;

    /// <summary>Чужой движок внутри программы: звук играет он, а программа — его предок (WhatsApp).</summary>
    private static readonly string[] Hosts = ["msedgewebview2.exe"];

    /// <summary>Программы для звонков: их видно и до звонка, пока они ещё не играли звук.</summary>
    private static readonly string[] CallApps =
        ["WhatsApp.Root", "WhatsApp", "Telegram", "Zoom", "ms-teams", "Teams", "Skype", "Viber", "Signal", "Element", "TeamSpeak", "ts3client_win64", "Mumble"];

    /// <summary>Служебные программы: их звук соединять незачем.</summary>
    private static readonly string[] Hidden = ["Xoard", "explorer", "wallpaper32", "wallpaper64", "steamwebhelper", "NVIDIA Overlay", "ShellExperienceHost", "SearchHost", "StartMenuExperienceHost"];

    /// <summary>Процесс самой программы: выше по родителям, пока это тот же exe или встроенный движок.</summary>
    public static int OwnerOf(int pid, IReadOnlyDictionary<int, ProcessNode> processes)
    {
        var current = pid;
        for (var depth = 0; depth < MaxDepth && processes.TryGetValue(current, out var node); depth++)
        {
            if (node.Parent <= 4 || node.Parent == current || !processes.TryGetValue(node.Parent, out var parent))
                break;
            if (!SameName(parent.Name, node.Name) && !Hosts.Contains(node.Name, StringComparer.OrdinalIgnoreCase))
                break;
            current = node.Parent;
        }

        return current;
    }

    /// <summary>Ключ программы процесса или null, если процесса уже нет.</summary>
    public static string? KeyOf(int pid, IReadOnlyDictionary<int, ProcessNode> processes) =>
        processes.TryGetValue(OwnerOf(pid, processes), out var node) ? Path.GetFileNameWithoutExtension(node.Name) : null;

    public static bool IsCallApp(string key) => CallApps.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Все программы, которые можно соединить с Discord: со звуком и для звонков. Нет самого Discord, Xoard с
    /// его дочерними процессами и предков Xoard и Discord (их дерево захватило бы и сам Xoard или Discord).
    /// </summary>
    public static IReadOnlyList<FoundProgram> Find(
        IReadOnlyDictionary<int, bool> sessions, IReadOnlyDictionary<int, ProcessNode> processes, int self)
    {
        var protectedPids = processes.Where(p => SetupChecks.IsDiscord(p.Value.Name)).Select(p => p.Key).Append(self).ToList();
        var found = new Dictionary<string, (int Main, List<int> Sound, bool Active)>(StringComparer.OrdinalIgnoreCase);

        foreach (var (pid, active) in sessions)
        {
            if (Allowed(pid) && KeyOf(pid, processes) is { } key && !Hidden.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                var entry = found.TryGetValue(key, out var e) ? e : (Main: OwnerOf(pid, processes), Sound: [], Active: false);
                entry.Sound.Add(pid);
                found[key] = entry with { Active = entry.Active || active };
            }
        }

        foreach (var (pid, node) in processes)
        {
            var key = Path.GetFileNameWithoutExtension(node.Name);
            if (IsCallApp(key) && !found.ContainsKey(key) && OwnerOf(pid, processes) == pid && Allowed(pid))
                found[key] = (pid, [], false);
        }

        return [.. found.Select(f => new FoundProgram(f.Key, f.Value.Main, Topmost(f.Value.Sound, processes), f.Value.Active))];

        bool Allowed(int pid) => pid > 4 && processes.ContainsKey(pid) && !protectedPids.Any(p =>
            p == pid || AppSelection.IsAncestor(processes, p, pid) || AppSelection.IsAncestor(processes, pid, p));
    }

    /// <summary>Процессы Discord со звуком (верхние в дереве).</summary>
    public static IReadOnlyList<int> DiscordPids(IReadOnlyDictionary<int, bool> sessions, IReadOnlyDictionary<int, ProcessNode> processes) =>
        Topmost([.. sessions.Keys.Where(pid => processes.TryGetValue(pid, out var node) && SetupChecks.IsDiscord(node.Name))], processes);

    /// <summary>Предок захватывается вместе со всем деревом — потомка отдельно не берём, иначе звук удвоился бы.</summary>
    private static List<int> Topmost(IReadOnlyList<int> pids, IReadOnlyDictionary<int, ProcessNode> processes) =>
        [.. pids.Where(pid => !pids.Any(other => other != pid && AppSelection.IsAncestor(processes, other, pid)))];

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
