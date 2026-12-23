using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xoard.Core.Audio.Buffers;
using Xoard.Core.Audio.Dsp;

namespace Xoard.Core.Audio.Output;

/// <summary>
/// Звук одной программы на пути в шину: поток захвата программы пишет, поток рендера шины читает.
/// </summary>
internal sealed class ProgramFeed
{
    private const int RampMs = 30;

    private readonly ClockBridge bridge;
    private readonly SmoothedGain gain;
    private readonly Func<long> clock;
    private readonly float[] scratch = new float[ClockBridge.MaxBlockFrames * AudioFormat.Channels];
    private readonly float[] silence = new float[ClockBridge.MaxBlockFrames * AudioFormat.Channels];

    public ProgramFeed(int targetFillMs, float initialGain)
        : this(targetFillMs, initialGain, Stopwatch.GetTimestamp, Stopwatch.Frequency)
    {
    }

    internal ProgramFeed(int targetFillMs, float initialGain, Func<long> clock, long ticksPerSecond)
    {
        this.clock = clock;
        bridge = new ClockBridge(targetFillMs, clock, ticksPerSecond);
        gain = SmoothedGain.FromMilliseconds(RampMs, initialGain);
    }

    public ClockBridge Bridge => bridge;

    /// <summary>Громкость (линейная), плавно; 0 — программа временно не передаётся. Любой поток.</summary>
    public void SetGain(float linear) => gain.SetTarget(linear);

    public float GainTarget => gain.Target;

    /// <summary>Поток захвата программы: пакет float 48 кГц стерео (или тишина той же длины).</summary>
    public void OnPacket(ReadOnlySpan<float> stereo, bool silent)
    {
        var now = clock();
        var frames = stereo.Length / AudioFormat.Channels;
        // Один испорченный сэмпл обнулил бы в лимитере весь блок шины вместе с голосом
        var clean = !silent && SampleOps.IsAllFinite(stereo);
        for (var offset = 0; offset < frames; offset += ClockBridge.MaxBlockFrames)
        {
            var count = Math.Min(frames - offset, ClockBridge.MaxBlockFrames) * AudioFormat.Channels;
            bridge.Write(clean ? stereo.Slice(offset * AudioFormat.Channels, count) : silence.AsSpan(0, count));
        }

        bridge.Stamp(now, frames);
    }

    /// <summary>Поток рендера шины.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void MixInto(Span<float> bus)
    {
        var frames = Math.Min(bus.Length / AudioFormat.Channels, ClockBridge.MaxBlockFrames);
        var block = scratch.AsSpan(0, frames * AudioFormat.Channels);
        if (!bridge.Read(block))
            return;
        gain.Apply(block);
        SampleOps.Add(block, bus[..block.Length]);
    }
}

/// <summary>
/// Набор программ, которые звучат в шине. Список меняется целиком (копия), поэтому поток рендера
/// читает его без блокировок.
/// </summary>
internal sealed class ProgramFeeds : IBusSource
{
    private static readonly TimeSpan FadeOutTime = TimeSpan.FromMilliseconds(120);

    private readonly Lock gate = new();
    private ProgramFeed[] feeds = [];

    public int Count => Volatile.Read(ref feeds).Length;

    public void Add(ProgramFeed feed)
    {
        lock (gate)
            Volatile.Write(ref feeds, [.. feeds, feed]);
    }

    /// <summary>Убрать программу: сначала тихо увести громкость в ноль, чтобы не щёлкнуло.</summary>
    public async Task RemoveAsync(ProgramFeed feed)
    {
        feed.SetGain(0);
        await Task.Delay(FadeOutTime).ConfigureAwait(false);
        lock (gate)
            Volatile.Write(ref feeds, [.. feeds.Where(f => !ReferenceEquals(f, feed))]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void MixInto(Span<float> bus)
    {
        foreach (var feed in Volatile.Read(ref feeds))
            feed.MixInto(bus);
    }
}
