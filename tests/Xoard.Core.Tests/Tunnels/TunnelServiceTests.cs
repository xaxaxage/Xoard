using System.Diagnostics;
using Xoard.Core.Audio;
using Xoard.Core.Audio.Devices;
using Xoard.Core.Config;
using Xoard.Core.Recording;
using Xoard.Core.Tunnels;

namespace Xoard.Core.Tests.Tunnels;

/// <summary>Когда туннель открыт, кого в нём слышно и когда он закрывается сам.</summary>
public sealed class TunnelServiceTests : IAsyncDisposable
{
    private const string WhatsApp = "WhatsApp.Root";
    private const int CallPid = 102;
    private const int DiscordPid = 201;

    private static readonly Dictionary<int, ProcessNode> Processes = new()
    {
        [100] = new(10, "WhatsApp.Root.exe"),
        [101] = new(100, "msedgewebview2.exe"),
        [CallPid] = new(101, "msedgewebview2.exe"),
        [200] = new(10, "Discord.exe"),
        [DiscordPid] = new(200, "Discord.exe"),
        [301] = new(10, "cs2.exe"),
    };

    private readonly AudioEngine engine = new();
    private readonly TunnelService service;
    private EngineStatus status = EngineStatus.Initial;
    private long now = Stopwatch.Frequency * 1000;

    public TunnelServiceTests() => service = new TunnelService(engine, () => status, () => now);

    public async ValueTask DisposeAsync()
    {
        await service.DisposeAsync();
        await engine.DisposeAsync();
    }

    [Fact]
    public void Nothing_is_captured_until_the_user_connects_a_program()
    {
        SecondCableInstalled();
        Assert.Empty(Poll());
        Assert.Equal(TunnelState.Off, Program().State);
    }

    [Fact]
    public void Without_the_second_cable_only_the_program_is_captured()
    {
        Poll();
        service.SetEnabled(WhatsApp, true);
        Assert.Equal(new Dictionary<int, TrackKind> { [CallPid] = TrackKind.Game }, Poll());
        Assert.Equal(TunnelState.OneWay, Program().State);
        Assert.Null(service.Snapshot.SecondMic);
    }

    [Fact]
    public void With_the_second_cable_discord_goes_back_to_the_program()
    {
        SecondCableInstalled(new ListeningApp(CallPid, "msedgewebview2"));
        Poll();
        service.SetEnabled(WhatsApp, true);
        Assert.Equal(new Dictionary<int, TrackKind> { [CallPid] = TrackKind.Game, [DiscordPid] = TrackKind.Discord }, Poll());
        Assert.Equal(TunnelState.TwoWay, Program().State);
        Assert.Equal("Hi-Fi Cable Output", service.Snapshot.SecondMic);

        service.SetEnabled(WhatsApp, false);
        Assert.Empty(Poll());
    }

    [Fact]
    public void Program_on_the_discord_microphone_is_muted_instead_of_echoing()
    {
        SecondCableInstalled();
        MainCableHeardBy(new ListeningApp(DiscordPid, "Discord"), new ListeningApp(CallPid, "msedgewebview2"));
        Poll();
        service.SetEnabled(WhatsApp, true);
        Poll();
        var call = Capture(CallPid, TrackKind.Game);
        Assert.Equal(0f, call.Feed!.GainTarget);
        Assert.Equal(TunnelState.Echo, Program().State);

        // Выбрали второй кабель — звук пошёл сразу
        MainCableHeardBy(new ListeningApp(DiscordPid, "Discord"));
        SecondCableInstalled(new ListeningApp(CallPid, "msedgewebview2"));
        Poll();
        Assert.Equal(1f, call.Feed.GainTarget);
        Assert.Equal(TunnelState.TwoWay, Program().State);
    }

    [Fact]
    public void Discord_on_the_second_cable_does_not_hear_itself()
    {
        SecondCableInstalled(new ListeningApp(DiscordPid, "Discord"));
        Poll();
        service.SetEnabled(WhatsApp, true);
        Poll();
        var discord = Capture(DiscordPid, TrackKind.Discord);
        Assert.Equal(0f, discord.Feed!.GainTarget);
        Assert.True(service.Snapshot.DiscordEcho);

        SecondCableInstalled();
        Poll();
        Assert.Equal(1f, discord.Feed.GainTarget);
        Assert.False(service.Snapshot.DiscordEcho);
    }

    [Fact]
    public void Push_to_talk_does_not_flicker()
    {
        SecondCableInstalled(new ListeningApp(301, "cs2"));
        Poll(301);
        service.SetEnabled("cs2", true);
        Poll(301);
        SecondCableInstalled();       // кнопка отпущена — игра закрыла микрофон
        Skip(TimeSpan.FromSeconds(20));
        Poll(301);
        Assert.Equal(TunnelState.TwoWay, Program("cs2").State);
        Skip(TimeSpan.FromMinutes(3));
        Poll(301);
        Assert.Equal(TunnelState.OneWay, Program("cs2").State);
    }

    [Fact]
    public void Forgotten_tunnel_closes_itself()
    {
        var closed = new List<string>();
        service.Closed += closed.Add;
        Poll();
        service.SetEnabled(WhatsApp, true);
        Poll();

        // Звонок кончился: звука нет
        Skip(TimeSpan.FromMinutes(9));
        Poll([]);
        Assert.Equal(TunnelState.Waiting, Program().State);
        Assert.Empty(closed);

        Skip(TimeSpan.FromMinutes(2));
        Poll([]);
        Assert.Equal(["WhatsApp"], closed);
        Assert.False(Program().Enabled);

        // Новый звонок сам в Discord не попадёт
        Assert.Empty(Poll());
    }

    [Fact]
    public void Long_call_stays_connected()
    {
        Poll();
        service.SetEnabled(WhatsApp, true);
        for (var i = 0; i < 30; i++)
        {
            Skip(TimeSpan.FromMinutes(1));
            Poll();
        }

        Assert.True(Program().Enabled);
    }

    [Fact]
    public void Levels_follow_the_sliders_and_a_switched_off_program_goes_silent()
    {
        SecondCableInstalled();
        Poll();
        service.SetEnabled(WhatsApp, true);
        Poll();
        var call = Capture(CallPid, TrackKind.Game);
        var discord = Capture(DiscordPid, TrackKind.Discord);
        service.SetLevels(0.5f, 2f);
        Assert.Equal(0.125f, call.Feed!.GainTarget, 4);
        Assert.Equal(4f, discord.Feed!.GainTarget, 4);

        service.SetEnabled(WhatsApp, false);
        Assert.Equal(0f, call.Feed.GainTarget);
        Assert.Equal(0f, discord.Feed.GainTarget);
    }

    [Fact]
    public void Texts_say_which_microphone_to_choose()
    {
        var program = new TunnelProgram("x", "WhatsApp", true, TunnelState.OneWay);
        Assert.Contains("«Hi-Fi Cable Output»", TunnelTexts.Status(program, "Hi-Fi Cable Output"), StringComparison.Ordinal);
        Assert.DoesNotContain("микрофон", TunnelTexts.Status(program, null), StringComparison.Ordinal);
        Assert.Equal("", TunnelTexts.Status(program with { Enabled = false, State = TunnelState.Off }, null));
        Assert.Contains("Hi-Fi Cable", TunnelTexts.Hint(TunnelSnapshot.Empty), StringComparison.Ordinal);
        Assert.Equal("Hi-Fi Cable Output", SecondCable.ShortName("Hi-Fi Cable Output (VB-Audio Hi-Fi Cable)"));
        Assert.Equal("Hi-Fi Cable Output", SecondCable.ShortName(null));
    }

    [Fact]
    public void Levels_are_saved()
    {
        var path = Path.Combine(Path.GetTempPath(), $"xoard-tunnels-{Guid.NewGuid():N}.json");
        try
        {
            new ConfigStore(path).Save(new AppConfig { TunnelToDiscordLevel = 0.4f, TunnelToProgramsLevel = 1.6f });
            var loaded = new ConfigStore(path).Load();
            Assert.Equal(0.4f, loaded.TunnelToDiscordLevel);
            Assert.Equal(1.6f, loaded.TunnelToProgramsLevel);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private Dictionary<int, TrackKind> Poll(int program = CallPid) => Poll(new Dictionary<int, bool> { [program] = true, [DiscordPid] = true });

    private Dictionary<int, TrackKind> Poll(Dictionary<int, bool> sessions)
    {
        var wanted = service.Choose(sessions, Processes);
        service.AfterRefresh();
        return wanted;
    }

    private TunnelProgram Program(string key = WhatsApp) => service.Snapshot.Programs.Single(p => p.Key == key);

    private void Skip(TimeSpan time) => now += (long)(time.TotalSeconds * Stopwatch.Frequency);

    private void SecondCableInstalled(params ListeningApp[] listeners) =>
        status = status with { Tunnel = new SecondCableStatus(true, "Hi-Fi Cable Input", "Hi-Fi Cable Output (VB-Audio Hi-Fi Cable)", listeners) };

    private void MainCableHeardBy(params ListeningApp[] listeners) =>
        status = status with { VbCable = status.VbCable with { ListeningApps = listeners } };

    /// <summary>Петля захвата без устройства: проверяем только громкость её звука.</summary>
    private AppCapture Capture(int pid, TrackKind kind)
    {
        var capture = new AppCapture(pid, kind, "test", null!, null!);
        service.OnStarting(capture);
        return capture;
    }
}
