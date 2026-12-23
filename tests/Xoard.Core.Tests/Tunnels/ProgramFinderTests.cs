using Xoard.Core.Recording;
using Xoard.Core.Tunnels;

namespace Xoard.Core.Tests.Tunnels;

/// <summary>Какие программы предлагать соединить с Discord и чьи процессы захватывать.</summary>
public class ProgramFinderTests
{
    private const int Self = 900;

    // Как на настоящем компьютере: WhatsApp играет звук через встроенный движок Edge, Discord — через дочерний процесс
    private static readonly Dictionary<int, ProcessNode> Processes = new()
    {
        [10] = new(4, "sihost.exe"),
        [20] = new(10, "explorer.exe"),
        [100] = new(10, "WhatsApp.Root.exe"),
        [101] = new(100, "msedgewebview2.exe"),
        [102] = new(101, "msedgewebview2.exe"),
        [200] = new(20, "Discord.exe"),
        [201] = new(200, "Discord.exe"),
        [300] = new(20, "steam.exe"),
        [301] = new(300, "cs2.exe"),
        [302] = new(300, "steamwebhelper.exe"),
        [400] = new(20, "chrome.exe"),
        [401] = new(400, "chrome.exe"),
        [402] = new(400, "chrome.exe"),
        [Self] = new(20, "Xoard.exe"),
        [901] = new(Self, "msedgewebview2.exe"),
        [500] = new(20, "Telegram.exe"),
    };

    private static Dictionary<int, bool> Playing(params int[] pids) => pids.ToDictionary(p => p, _ => true);

    private static FoundProgram? Find(string key, Dictionary<int, bool> sessions) =>
        ProgramFinder.Find(sessions, Processes, Self).SingleOrDefault(p => p.Key == key);

    [Fact]
    public void Whatsapp_is_found_by_the_engine_inside_it()
    {
        var app = Find("WhatsApp.Root", Playing(102));

        Assert.NotNull(app);
        Assert.Equal(100, app.MainPid);
        Assert.Equal([102], app.SoundPids);
        Assert.True(app.Active);
    }

    [Fact]
    public void Game_started_from_steam_is_the_game_not_steam()
    {
        var programs = ProgramFinder.Find(Playing(301), Processes, Self);

        Assert.Equal([301], programs.Single(p => p.Key == "cs2").SoundPids);
        Assert.DoesNotContain(programs, p => p.Key == "steam");
    }

    [Fact]
    public void Discord_and_xoard_and_their_parents_are_never_offered()
    {
        var programs = ProgramFinder.Find(Playing(201, Self, 901, 20, 302, 0, 4), Processes, Self);

        // Остались только программы для звонков, которые запущены
        Assert.Equal(["Telegram", "WhatsApp.Root"], programs.Select(p => p.Key).Order());
        Assert.All(programs, p => Assert.False(p.Active));
        Assert.All(programs, p => Assert.Empty(p.SoundPids));
    }

    [Fact]
    public void One_program_with_several_sounding_processes_is_captured_once_per_branch()
    {
        // Два соседних процесса — оба; процесс и его предок — только предок, иначе звук удвоится
        Assert.Equal([401, 402], Find("chrome", Playing(401, 402))!.SoundPids.Order());
        Assert.Equal([400], Find("chrome", Playing(400, 401))!.SoundPids);
    }

    [Fact]
    public void Paused_session_is_listed_but_not_active()
    {
        var app = Find("chrome", new Dictionary<int, bool> { [401] = false });
        Assert.NotNull(app);
        Assert.False(app.Active);
    }

    [Fact]
    public void Discord_is_captured_from_its_top_sounding_process()
    {
        Assert.Equal([201], ProgramFinder.DiscordPids(Playing(201, 102), Processes));
        Assert.Equal([200], ProgramFinder.DiscordPids(Playing(200, 201), Processes));
    }

    [Theory]
    [InlineData("chrome", "Google Chrome", "Google Chrome")]
    [InlineData("cs2", "", "cs2")]
    [InlineData("cs2", null, "cs2")]
    [InlineData("game", "Очень длинное описание программы, которое не поместится", "game")]
    public void Name_comes_from_a_short_description(string key, string? description, string expected) =>
        Assert.Equal(expected, ProgramNames.Choose(key, description));
}
