using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Xoard.Core.Audio;
using Xoard.Core.Audio.Mic;
using Xoard.Core.Audio.Output;

namespace Xoard.Core.Tests.Tunnels;

/// <summary>
/// Туннель целиком, без устройств: микрофон, Discord и звонок — три разных тона, у каждого свои часы;
/// два кабеля тоже идут от своих часов. Смотрим, какие тона слышно в каком кабеле.
/// </summary>
public class TunnelAudioTests
{
    private const long TicksPerSecond = 10_000_000;
    private const int Rate = AudioFormat.SampleRate;
    private const int Packet = 480;
    private const double VoiceHz = 300;
    private const double DiscordHz = 700;
    private const double CallHz = 1100;
    private const double Amplitude = 0.2;

    [Fact]
    public void Each_side_hears_the_other_and_never_itself()
    {
        var sim = new Simulation(callPpm: 150, discordPpm: -200, secondCablePpm: 300);
        var (main, second) = sim.Run(seconds: 40);

        // Друзья в Discord: голос и звонок, без самих себя
        Assert.InRange(Level(main, VoiceHz), 0.19, 0.21);
        Assert.InRange(Level(main, CallHz, 150), 0.19, 0.21);
        Assert.True(Level(main, DiscordHz, -200) < 0.0005, "Discord услышал сам себя");

        // Собеседник в звонке: голос и Discord, без самого себя
        Assert.InRange(Level(second, VoiceHz, -300), 0.19, 0.21);
        Assert.InRange(Level(second, DiscordHz, -500), 0.19, 0.21);
        Assert.True(Level(second, CallHz, -150) < 0.0005, "собеседник услышал сам себя");

        // Ни одного провала: разные часы сводит ресемплер
        Assert.Equal(0, sim.Call.Bridge.Underruns + sim.Discord.Bridge.Underruns);
        Assert.Equal(0, sim.Call.Bridge.Overflows + sim.Discord.Bridge.Overflows);
        Assert.Equal(0, sim.Mic.Underruns);
    }

    [Fact]
    public void Switched_off_program_fades_out_without_a_click_and_comes_back()
    {
        var sim = new Simulation(callPpm: 0, discordPpm: 0, secondCablePpm: 0) { VoiceOn = false };
        sim.At(4, s => s.Call.SetGain(0));
        sim.At(6, s => s.Call.SetGain(1));
        var (main, _) = sim.Run(seconds: 9);

        Assert.True(Level(main, CallHz, 0, 4.5, 5.5) < 0.0005, "выключенная программа слышна");
        Assert.InRange(Level(main, CallHz, 0, 7, 8.5), 0.19, 0.21);

        // Самый резкий скачок — не больше, чем у самого тона: щелчков нет
        var limit = Amplitude * 2 * Math.PI * CallHz / Rate * 1.1;
        for (var n = 2 * Rate; n < main.Count; n++)
            Assert.True(Math.Abs(main[n] - main[n - 1]) < limit, $"щелчок на {n / (double)Rate:F3} с");
    }

    [Fact]
    public void Program_that_stops_and_starts_again_is_heard_again()
    {
        var sim = new Simulation(callPpm: 0, discordPpm: 0, secondCablePpm: 0) { VoiceOn = false, CallPause = (3, 5) };
        var (main, _) = sim.Run(seconds: 8);

        Assert.True(Level(main, CallHz, 0, 3.5, 4.8) < 0.0005);
        // Сразу после паузы часы ещё сводятся и высота чуть плывёт, поэтому громкость, а не точный тон
        Assert.InRange(Loudness(main, 5.2, 7.5), 0.19, 0.21);
        for (var t = 5.2; t < 7.5; t += 0.05)
            Assert.InRange(Loudness(main, t, t + 0.05), 0.18, 0.22);
        Assert.Equal(1, sim.Call.Bridge.Underruns);
    }

    [Fact]
    public void Broken_samples_from_a_program_do_not_silence_the_voice()
    {
        var feed = new ProgramFeed(30, 1f);
        var feeds = new ProgramFeeds();
        feeds.Add(feed);
        var bus = new BusRenderer(BusId.Cable, 1f, 1, new Constant(0.1f), feeds);
        bus.Warmup();
        var bad = new float[Packet * 2];
        Array.Fill(bad, float.NaN);
        var block = new float[Packet * 2];

        for (var i = 0; i < 20; i++)
        {
            feed.OnPacket(bad, silent: false);
            bus.Read(block);
        }

        Assert.Equal(0, bus.Limiter.NonFiniteBlocks);
        Assert.All(block, s => Assert.Equal(0.1f, s, 4));
    }

    [Fact]
    public async Task Removed_program_leaves_the_bus()
    {
        var feeds = new ProgramFeeds();
        var feed = new ProgramFeed(30, 1f);
        feeds.Add(feed);
        Assert.Equal(1, feeds.Count);
        await feeds.RemoveAsync(feed);
        Assert.Equal(0, feeds.Count);
    }

    [Fact]
    public void Sound_slider_does_not_change_the_program()
    {
        // Ползунок «Звуки друзьям» на нуле — звонок в Discord всё равно слышно
        var bus = new BusRenderer(BusId.Cable, 0f, 1, null, new Constant(0.25f));
        bus.Warmup();
        var block = new float[Packet * 2];
        bus.Read(block);
        bus.Read(block);
        Assert.All(block, s => Assert.Equal(0.25f, s, 4));
    }

    [Fact]
    public void Tunnel_mixing_does_not_allocate()
    {
        long now = 0;
        var feed = new ProgramFeed(30, 1f, () => now, TicksPerSecond);
        var feeds = new ProgramFeeds();
        feeds.Add(feed);
        var bus = new BusRenderer(BusId.Tunnel, 1f, 1, null, feeds);
        bus.Warmup();
        var packet = new float[Packet * 2];
        var block = new float[Packet * 2];
        long allocated = 0;
        for (var i = 0; i < 1000; i++)
        {
            now += TicksPerSecond / 100;
            var before = GC.GetAllocatedBytesForCurrentThread();
            feed.OnPacket(packet, silent: false);
            bus.Read(block);
            if (i > 200)
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Headphones_never_get_programs() =>
        Assert.Throws<ArgumentException>(() => new BusRenderer(BusId.Headphones, 1f, 1, null, new ProgramFeeds()));

    /// <summary>Амплитуда тона в записи (корреляция с синусом и косинусом за целое число секунд).</summary>
    private static double Level(List<float> samples, double hz, double ppm = 0, double from = -1, double to = -1)
    {
        var start = from < 0 ? samples.Count - (10 * Rate) : (int)(from * Rate);
        var end = to < 0 ? samples.Count : (int)(to * Rate);
        double best = 0;
        // Часы плавают вокруг заданной разницы — берём лучшее по близким частотам
        for (var d = -20; d <= 20; d += 2)
        {
            double re = 0, im = 0;
            var w = 2 * Math.PI * hz * (1 + ((ppm + d) * 1e-6)) / Rate;
            for (var n = start; n < end; n++)
            {
                re += samples[n] * Math.Cos(w * n);
                im += samples[n] * Math.Sin(w * n);
            }

            best = Math.Max(best, 2 * Math.Sqrt((re * re) + (im * im)) / (end - start));
        }

        return best;
    }

    /// <summary>Амплитуда по средней мощности (когда звучит только один тон).</summary>
    private static double Loudness(List<float> samples, double from, double to)
    {
        double sum = 0;
        var start = (int)(from * Rate);
        var end = (int)(to * Rate);
        for (var n = start; n < end; n++)
            sum += samples[n] * samples[n];
        return Math.Sqrt(2 * sum / (end - start));
    }

    private sealed class Constant(float value) : IBusSource
    {
        public void MixInto(Span<float> bus)
        {
            foreach (ref var s in bus)
                s += value;
        }
    }

    private sealed class Simulation
    {
        private readonly double callPpm;
        private readonly double discordPpm;
        private readonly double secondPpm;
        private readonly List<(double Second, Action<Simulation> Action)> actions = [];
        private long now;

        public Simulation(double callPpm, double discordPpm, double secondCablePpm)
        {
            this.callPpm = callPpm;
            this.discordPpm = discordPpm;
            secondPpm = secondCablePpm;
            Mic = new MicPassthrough(30, 20, () => now, TicksPerSecond) { SecondEnabled = true };
            Mic.Attach(WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2), MicChannelMode.Average);
            Call = new ProgramFeed(30, 1f, () => now, TicksPerSecond);
            Discord = new ProgramFeed(30, 1f, () => now, TicksPerSecond);
        }

        public MicPassthrough Mic { get; }

        public ProgramFeed Call { get; }

        public ProgramFeed Discord { get; }

        public bool VoiceOn { get; init; } = true;

        /// <summary>Когда программа не присылает пакетов, секунды.</summary>
        public (double From, double To)? CallPause { get; init; }

        public void At(double second, Action<Simulation> action) => actions.Add((second, action));

        public (List<float> Main, List<float> Second) Run(int seconds)
        {
            var toDiscord = new ProgramFeeds();
            toDiscord.Add(Call);
            var toPrograms = new ProgramFeeds();
            toPrograms.Add(Discord);
            var main = new BusRenderer(BusId.Cable, 1f, 1, Mic, toDiscord);
            var second = new BusRenderer(BusId.Tunnel, 1f, 1, Mic.Second, toPrograms);
            main.Warmup();
            second.Warmup();

            var random = new Random(7);
            var mic = new Source(VoiceOn ? VoiceHz : 0, 0, random);
            var call = new Source(CallHz, callPpm, random);
            var discord = new Source(DiscordHz, discordPpm, random);
            var mainOut = new List<float>(seconds * Rate);
            var secondOut = new List<float>(seconds * Rate);
            var block = new float[Packet * 2];
            long mainBlocks = 0, secondBlocks = 0;
            var end = seconds * TicksPerSecond;

            while (true)
            {
                var nextMain = Due(mainBlocks, 0);
                var nextSecond = Due(secondBlocks, secondPpm);
                var next = Math.Min(Math.Min(nextMain, nextSecond), Math.Min(mic.Next, Math.Min(call.Next, discord.Next)));
                if (next >= end)
                    return (mainOut, secondOut);
                now = next;
                foreach (var a in actions.Where(a => a.Second * TicksPerSecond <= now).ToList())
                {
                    a.Action(this);
                    actions.Remove(a);
                }

                if (next == mic.Next)
                {
                    Mic.OnPacket(MemoryMarshal.AsBytes(mic.Take()), AudioClientBufferFlags.None);
                }
                else if (next == call.Next)
                {
                    var packet = call.Take();
                    var t = now / (double)TicksPerSecond;
                    if (CallPause is not { } pause || t < pause.From || t > pause.To)
                        Call.OnPacket(packet, silent: false);
                }
                else if (next == discord.Next)
                {
                    Discord.OnPacket(discord.Take(), silent: false);
                }
                else if (next == nextMain)
                {
                    main.Read(block);
                    Collect(block, mainOut);
                    mainBlocks++;
                }
                else
                {
                    second.Read(block);
                    Collect(block, secondOut);
                    secondBlocks++;
                }
            }
        }

        private static long Due(long blocks, double ppm) => (long)(blocks * Packet / (Rate * (1 + (ppm * 1e-6))) * TicksPerSecond);

        private static void Collect(float[] block, List<float> output)
        {
            for (var f = 0; f < Packet; f++)
                output.Add(block[2 * f]);
        }
    }

    /// <summary>Источник пакетов по 10 мс со своими часами и дрожанием прихода до 3 мс.</summary>
    private sealed class Source
    {
        private readonly double hz;
        private readonly double rate;
        private readonly Random random;
        private readonly float[] packet = new float[Packet * 2];
        private long sample;
        private long index;

        public Source(double hz, double ppm, Random random)
        {
            this.hz = hz;
            this.random = random;
            rate = Rate * (1 + (ppm * 1e-6));
            Schedule();
        }

        public long Next { get; private set; }

        public ReadOnlySpan<float> Take()
        {
            for (var f = 0; f < Packet; f++)
            {
                var v = hz == 0 ? 0f : (float)(Amplitude * Math.Sin(2 * Math.PI * hz * sample / Rate));
                packet[2 * f] = v;
                packet[(2 * f) + 1] = v;
                sample++;
            }

            index++;
            Schedule();
            return packet;
        }

        private void Schedule() =>
            Next = Math.Max(Next + 1, (long)(((index + 1) * Packet / rate * TicksPerSecond) + (random.NextDouble() * 0.003 * TicksPerSecond)));
    }
}
