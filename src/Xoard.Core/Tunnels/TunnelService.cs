using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using Xoard.Core.Audio;
using Xoard.Core.Audio.Devices;
using Xoard.Core.Audio.Dsp;
using Xoard.Core.Audio.Output;
using Xoard.Core.Diagnostics;
using Xoard.Core.Recording;
using Xoard.Core.Shell;

namespace Xoard.Core.Tunnels;

/// <summary>Что происходит в туннеле программы.</summary>
public enum TunnelState
{
    /// <summary>Выключен.</summary>
    Off,

    /// <summary>Включён, но программа сейчас ничего не играет.</summary>
    Waiting,

    /// <summary>Discord слышит программу, а она Discord — нет (в ней выбран другой микрофон).</summary>
    OneWay,

    /// <summary>Слышат друг друга.</summary>
    TwoWay,

    /// <summary>
    /// В программе выбран CABLE Output — тот же микрофон, что у Discord. Там услышали бы сами себя, поэтому
    /// её звук в Discord не идёт.
    /// </summary>
    Echo,
}

/// <summary>Программа в списке туннелей.</summary>
public sealed record TunnelProgram(string Key, string Name, bool Enabled, TunnelState State);

/// <summary>Список программ и второй микрофон.</summary>
/// <param name="Programs">Программы: для звонков первыми, дальше по имени.</param>
/// <param name="SecondMic">Микрофон, который надо выбрать в программах; null — второй кабель не установлен.</param>
/// <param name="DiscordEcho">Discord слушает второй кабель — его друзья услышали бы сами себя.</param>
public sealed record TunnelSnapshot(IReadOnlyList<TunnelProgram> Programs, string? SecondMic, bool DiscordEcho)
{
    public static TunnelSnapshot Empty { get; } = new([], null, false);

    public bool Same(TunnelSnapshot other) =>
        SecondMic == other.SecondMic && DiscordEcho == other.DiscordEcho && Programs.SequenceEqual(other.Programs);
}

/// <summary>
/// Туннели между программами. В середине — Discord: звук включённых программ (звонок WhatsApp, игра) идёт
/// друзьям в Discord вместе с голосом, а звук Discord — в микрофон второго кабеля, который выбран в этих
/// программах. Сами программы друг друга не слышат, поэтому второго кабеля хватает на все.
/// </summary>
/// <remarks>
/// Туннели не запоминаются между запусками и закрываются сами, если программа молчит
/// <see cref="CloseAfter"/>: чужой звонок не должен уйти в Discord из-за забытого переключателя.
/// </remarks>
public sealed class TunnelService : IAsyncDisposable
{
    /// <summary>Через сколько без звука туннель закрывается сам.</summary>
    public static readonly TimeSpan CloseAfter = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan KeepInList = TimeSpan.FromMinutes(2);

    // Игра открывает микрофон, только пока зажата кнопка разговора, — помним, что она слушала
    private static readonly TimeSpan KeepSecondMic = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan KeepMainMic = TimeSpan.FromSeconds(30);

    private readonly AudioEngine engine;
    private readonly Func<EngineStatus> engineStatus;
    private readonly Func<long> clock;
    private readonly AppAudioCaptures? captures;
    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<AppCapture> programs = [];
    private readonly HashSet<AppCapture> discords = [];
    private Dictionary<int, string> keyByPid = [];
    private Timer? timer;
    private float toDiscord = 1f;
    private float toPrograms = 1f;
    private TunnelSnapshot snapshot = TunnelSnapshot.Empty;

    public TunnelService(AudioEngine engine)
        : this(engine, null, Stopwatch.GetTimestamp)
    {
    }

    /// <summary>Со своими часами (тики Stopwatch) и состоянием движка — для тестов.</summary>
    internal TunnelService(AudioEngine engine, Func<EngineStatus>? status, Func<long> clock)
    {
        ArgumentNullException.ThrowIfNull(engine);
        this.engine = engine;
        this.clock = clock;
        engineStatus = status ?? (() => engine.Status);
        if (!AppAudioCaptures.Supported)
            return;
        captures = new AppAudioCaptures(Choose);
        captures.Starting += OnStarting;
        captures.Stopped += OnStopped;
        captures.DataAvailable += static (capture, buffer, flags) =>
            capture.Feed?.OnPacket(MemoryMarshal.Cast<byte, float>(buffer), (flags & AudioClientBufferFlags.Silent) != 0);
    }

    /// <summary>Список изменился (поток опроса).</summary>
    public event Action<TunnelSnapshot>? Changed;

    /// <summary>Туннель закрылся сам: программа долго молчала. Имя программы.</summary>
    public event Action<string>? Closed;

    /// <summary>Туннели возможны (Windows 10 2004+).</summary>
    public static bool Supported => AppAudioCaptures.Supported;

    public TunnelSnapshot Snapshot => Volatile.Read(ref snapshot);

    /// <summary>Нужен ли список программ прямо сейчас (окно на экране). Включённые туннели работают и без него.</summary>
    public bool Watching { get; set; } = true;

    /// <summary>Начать следить за программами.</summary>
    public void Start()
    {
        if (captures is not null)
            timer ??= new Timer(_ => _ = TickAsync(), null, TimeSpan.Zero, Interval);
    }

    /// <summary>Соединить программу с Discord или разъединить.</summary>
    public void SetEnabled(string key, bool enabled)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(key, out var entry) || entry.Enabled == enabled)
                return;
            entry.Enabled = enabled;
            entry.LastActive = clock();
            ApplyGains();
        }

        Breadcrumbs.Write($"туннель «{key}»: {(enabled ? "включён" : "выключен")}");
        Publish();
        _ = TickAsync();
    }

    /// <summary>Громкость программ для друзей в Discord и Discord для программ: положение ползунка 0..2.</summary>
    public void SetLevels(float programsToDiscord, float discordToPrograms)
    {
        lock (gate)
        {
            toDiscord = VolumeCurve.ToGain(VolumeCurve.ClampLevel(programsToDiscord));
            toPrograms = VolumeCurve.ToGain(VolumeCurve.ClampLevel(discordToPrograms));
            ApplyGains();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (timer is not null)
            await timer.DisposeAsync().ConfigureAwait(false);
        if (captures is not null)
            await captures.DisposeAsync().ConfigureAwait(false);
    }

    private async Task TickAsync()
    {
        bool busy;
        lock (gate)
            busy = entries.Values.Any(e => e.Enabled) || programs.Count > 0 || discords.Count > 0;
        if (captures is null || (!busy && !Watching))
            return;
        await captures.RefreshAsync().ConfigureAwait(false);
        AfterRefresh();
    }

    /// <summary>Список программ обновлён: закрыть забытые туннели, поправить громкости, показать.</summary>
    internal void AfterRefresh()
    {
        CloseSilent();
        lock (gate)
            ApplyGains();   // программа могла сменить микрофон
        Publish();
    }

    /// <summary>Поток опроса: обновить список программ и решить, кого захватывать.</summary>
    internal Dictionary<int, TrackKind> Choose(IReadOnlyDictionary<int, bool> sessions, IReadOnlyDictionary<int, ProcessNode> processes)
    {
        var found = ProgramFinder.Find(sessions, processes, Environment.ProcessId);

        // Имена читаются из файлов программ — не под блокировкой: её ждёт поток окна
        List<FoundProgram> fresh;
        lock (gate)
            fresh = [.. found.Where(p => !entries.ContainsKey(p.Key))];
        var names = fresh.ToDictionary(p => p.Key, p => ProgramNames.For(p.Key, p.MainPid), StringComparer.OrdinalIgnoreCase);

        var wanted = new Dictionary<int, TrackKind>();
        var keys = new Dictionary<int, string>();
        lock (gate)
        {
            var now = clock();
            foreach (var entry in entries.Values)
                entry.Running = entry.Active = false;
            foreach (var program in found)
            {
                if (!entries.TryGetValue(program.Key, out var entry))
                    entries[program.Key] = entry = new Entry(program.Key, names[program.Key]);
                entry.Running = true;
                entry.Active = program.Active;
                if (program.Active)
                    entry.LastActive = entry.LastHeard = now;
                foreach (var pid in program.SoundPids)
                {
                    keys[pid] = program.Key;
                    if (entry.Enabled)
                        wanted[pid] = TrackKind.Game;
                }
            }

            // Кто слушает кабели: по процессу захвата — к программе
            var status = engineStatus();
            var main = Keys(status.VbCable.ListeningApps);
            var second = Keys(status.Tunnel.ListeningApps);
            foreach (var entry in entries.Values)
            {
                if (second.Contains(entry.Key))
                    (entry.SecondSeen, entry.MainSeen) = (now, 0);   // выбрали правильный микрофон
                if (main.Contains(entry.Key))
                    entry.MainSeen = now;
                entry.HearsMain = entry.MainSeen != 0 && Elapsed(entry.MainSeen) < KeepMainMic;
                entry.HearsSecond = entry.SecondSeen != 0 && Elapsed(entry.SecondSeen) < KeepSecondMic;
            }

            keyByPid = keys;
            if (status.Tunnel.Installed && entries.Values.Any(e => e.Enabled))
            {
                foreach (var pid in ProgramFinder.DiscordPids(sessions, processes))
                    wanted[pid] = TrackKind.Discord;
            }
        }

        return wanted;

        HashSet<string> Keys(IReadOnlyList<ListeningApp> apps) =>
            apps.Select(a => ProgramFinder.KeyOf(a.ProcessId, processes)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal void OnStarting(AppCapture capture)
    {
        // Начинаем с тишины: громкость поставит ApplyGains, плавно
        var feed = new ProgramFeed(engineStatus().Mic.TargetMs is > 0 and var ms ? ms : 30, 0f);
        capture.Feed = feed;
        lock (gate)
        {
            (capture.Kind == TrackKind.Discord ? discords : programs).Add(capture);
            ApplyGains();
        }

        (capture.Kind == TrackKind.Discord ? engine.ToPrograms : engine.ToDiscord).Add(feed);
    }

    internal void OnStopped(AppCapture capture)
    {
        lock (gate)
        {
            programs.Remove(capture);
            discords.Remove(capture);
        }

        if (capture.Feed is { } feed)
            _ = (capture.Kind == TrackKind.Discord ? engine.ToPrograms : engine.ToDiscord).RemoveAsync(feed);
    }

    /// <summary>Поставить громкости (под блокировкой): кто выключен или услышал бы сам себя — тишина.</summary>
    private void ApplyGains()
    {
        foreach (var capture in programs)
        {
            var on = keyByPid.TryGetValue(capture.Pid, out var key) && entries.TryGetValue(key, out var entry) && entry is { Enabled: true, HearsMain: false };
            capture.Feed?.SetGain(on ? toDiscord : 0f);
        }

        var discordOn = !DiscordHearsSecond && entries.Values.Any(e => e.Enabled);
        foreach (var capture in discords)
            capture.Feed?.SetGain(discordOn ? toPrograms : 0f);
    }

    private TimeSpan Elapsed(long from) => Stopwatch.GetElapsedTime(from, clock());

    private bool DiscordHearsSecond => engineStatus().Tunnel.ListeningApps.Any(a => SetupChecks.IsDiscord(a.ProcessName));

    /// <summary>Закрыть туннели программ, которые долго молчат.</summary>
    private void CloseSilent()
    {
        List<Entry> silent;
        lock (gate)
        {
            silent = [.. entries.Values.Where(e => e.Enabled && !e.Active && Elapsed(e.LastActive) > CloseAfter)];
            foreach (var entry in silent)
                entry.Enabled = false;
        }

        foreach (var entry in silent)
        {
            Breadcrumbs.Write($"туннель «{entry.Key}»: закрыт, долго без звука");
            Closed?.Invoke(entry.Name);
        }
    }

    private void Publish()
    {
        var status = engineStatus();
        TunnelSnapshot next;
        lock (gate)
        {
            var shown = entries.Values
                .Where(e => e.Enabled || (e.Running && (e.Active || ProgramFinder.IsCallApp(e.Key)
                    || (e.LastHeard != 0 && Elapsed(e.LastHeard) < KeepInList))))
                .OrderBy(e => ProgramFinder.IsCallApp(e.Key) ? 0 : 1)
                .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(e => new TunnelProgram(e.Key, e.Name, e.Enabled, StateOf(e)))
                .ToList();
            next = new TunnelSnapshot(shown,
                status.Tunnel.Installed ? SecondCable.ShortName(status.Tunnel.CaptureName) : null,
                DiscordHearsSecond);
            if (next.Same(snapshot))
                return;
            Volatile.Write(ref snapshot, next);
        }

        Changed?.Invoke(next);
    }

    private static TunnelState StateOf(Entry e) => e switch
    {
        { Enabled: false } => TunnelState.Off,
        { HearsMain: true } => TunnelState.Echo,
        { HearsSecond: true } => TunnelState.TwoWay,
        { Active: true } => TunnelState.OneWay,
        _ => TunnelState.Waiting,
    };

    /// <summary>Программа, которую видели (под блокировкой).</summary>
    private sealed class Entry(string key, string name)
    {
        public string Key { get; } = key;

        public string Name { get; } = name;

        public bool Enabled { get; set; }

        public bool Running { get; set; }

        public bool Active { get; set; }

        public bool HearsMain { get; set; }

        public bool HearsSecond { get; set; }

        /// <summary>Когда слушала CABLE Output и микрофон второго кабеля (0 — нет).</summary>
        public long MainSeen { get; set; }

        public long SecondSeen { get; set; }

        /// <summary>Когда последний раз играла (или когда включили) — для самозакрытия.</summary>
        public long LastActive { get; set; }

        /// <summary>Когда последний раз играла — чтобы не пропадала из списка между звуками.</summary>
        public long LastHeard { get; set; }
    }
}
