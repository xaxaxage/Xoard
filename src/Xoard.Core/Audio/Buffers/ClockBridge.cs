using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xoard.Core.Audio.Dsp;
using Xoard.Core.Audio.Mic;

namespace Xoard.Core.Audio.Buffers;

/// <summary>
/// Мост между двумя независимыми часами: один поток захвата пишет (<see cref="Write"/>, затем
/// <see cref="Stamp"/>), один поток рендера читает (<see cref="Read"/>). Разницу часов убирает ресемплер
/// с коэффициентом от <see cref="DriftController"/>. Между потоками — только SPSC-кольцо и «штамп»
/// последнего пакета под seqlock: без блокировок и выделений.
/// </summary>
/// <remarks>
/// Заполнение оценивается по времени ПРИХОДА пакетов (ревью M3), а не по QPC устройства:
/// W(сейчас) = записано_к_последнему_пакету + min((сейчас − приход)·fs, размер_пакета).
/// Это убирает «пилу» от пакетного прихода без доверия к меткам драйвера.
/// </remarks>
internal sealed class ClockBridge
{
    /// <summary>Самый большой блок чтения, кадров.</summary>
    public const int MaxBlockFrames = 8_192;

    private const int RingFrames = 16_384;                            // ≈ 341 мс
    private const int FadeInFrames = AudioFormat.SampleRate / 200;    // 5 мс
    private const int FadeOutFrames = AudioFormat.SampleRate / 500;   // 2 мс

    private readonly FloatRing ring = new(RingFrames);
    private readonly PolyphaseResampler resampler = new(AudioFormat.Channels, MaxBlockFrames);
    private readonly DriftController drift = new();
    private readonly float[] ringScratch = new float[(MaxBlockFrames + 64) * AudioFormat.Channels];
    private readonly long ticksPerSecond;
    private readonly Func<long> clock;

    // Штамп последнего пакета (seqlock): нечётный seq — запись в процессе
    private int stampSeq;
    private long stampFrames;
    private long stampTicks;
    private int stampPacketFrames;

    private long staleBefore;               // кадры, записанные до подключения источника (остатки прошлой сессии)
    private int targetFrames;
    private int resyncRequested = 1;
    private int fadeInLeft;
    private double warmStartPpm;

    private long underruns;
    private long overflows;
    private long resyncs;
    private long droppedFrames;
    private double lastFillFrames;

    public ClockBridge(int targetFillMs)
        : this(targetFillMs, Stopwatch.GetTimestamp, Stopwatch.Frequency)
    {
    }

    /// <summary>Со своими часами (тики) — для тестов и моделирования.</summary>
    internal ClockBridge(int targetFillMs, Func<long> clock, long ticksPerSecond)
    {
        this.clock = clock;
        this.ticksPerSecond = ticksPerSecond;
        TargetFillMs = targetFillMs;
    }

    /// <summary>Целевое заполнение буфера (задержка), мс.</summary>
    public int TargetFillMs
    {
        get => targetFrames * 1000 / AudioFormat.SampleRate;
        set
        {
            Volatile.Write(ref targetFrames, Math.Clamp(value, 10, 200) * AudioFormat.SampleRate / 1000);
            RequestResync();
        }
    }

    public long Underruns => Interlocked.Read(ref underruns);

    public long Overflows => Interlocked.Read(ref overflows);

    public long Resyncs => Interlocked.Read(ref resyncs);

    public long DroppedFrames => Interlocked.Read(ref droppedFrames);

    /// <summary>Тик последнего пакета, 0 — ещё не было.</summary>
    public long LastPacketTicks => Volatile.Read(ref stampTicks);

    public double DriftPpm => drift.EstimatedPpm;

    public bool Locked => drift.Locked;

    public double FillMs => Volatile.Read(ref lastFillFrames) * 1000.0 / AudioFormat.SampleRate;

    /// <summary>
    /// Новый источник: всё, что записано раньше, читатель выбросит. Звать, пока писатель не пишет.
    /// <paramref name="ppmHint"/> — известный дрейф этой пары устройств для быстрого захвата.
    /// </summary>
    public void Restart(double ppmHint = 0)
    {
        warmStartPpm = ppmHint;
        Volatile.Write(ref staleBefore, ring.FramesWritten);
        RequestResync();
    }

    /// <summary>Запросить пересинхронизацию (тихий перезапуск буфера).</summary>
    public void RequestResync() => Volatile.Write(ref resyncRequested, 1);

    /// <summary>Поток захвата: кадры пакета (пакет можно писать частями).</summary>
    public void Write(ReadOnlySpan<float> stereo)
    {
        var frames = stereo.Length / AudioFormat.Channels;
        var written = ring.Write(stereo);
        if (written < frames)
            Interlocked.Add(ref droppedFrames, frames - written);
    }

    /// <summary>Поток захвата: пакет записан целиком — сколько в нём кадров и когда он пришёл.</summary>
    public void Stamp(long now, int packetFrames)
    {
        Interlocked.Increment(ref stampSeq);
        Volatile.Write(ref stampFrames, ring.FramesWritten);
        Volatile.Write(ref stampTicks, now);
        Volatile.Write(ref stampPacketFrames, packetFrames);
        Interlocked.Increment(ref stampSeq);
    }

    /// <summary>
    /// Поток рендера: следующий блок (не больше <see cref="MaxBlockFrames"/> кадров). false — звука нет
    /// (ещё не накопился или источник молчит), <paramref name="output"/> не тронут.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public bool Read(Span<float> output)
    {
        var frames = output.Length / AudioFormat.Channels;
        if (frames == 0 || !TryReadStamp(out var written, out var ticks, out var packetFrames) || written == 0)
            return false;

        var target = Volatile.Read(ref targetFrames);
        if (Volatile.Read(ref resyncRequested) != 0)
        {
            // Остатки прошлой сессии (до переподключения источника) не играем
            var stale = Volatile.Read(ref staleBefore) - ring.FramesRead;
            if (stale > 0)
                ring.Skip((int)Math.Min(stale, int.MaxValue));

            // Ждём, пока наберётся целевое заполнение, лишнее выбрасываем — затем мягко входим
            var available = ring.AvailableFrames;
            if (available < target)
                return false;
            ring.Skip(available - target);
            resampler.Reset();
            drift.Reset(warmStartPpm);
            fadeInLeft = FadeInFrames;
            Volatile.Write(ref resyncRequested, 0);
            Interlocked.Increment(ref resyncs);
        }

        var now = clock();
        var sincePacket = Math.Clamp((now - ticks) * (double)AudioFormat.SampleRate / ticksPerSecond, 0, packetFrames);
        var fill = (written + sincePacket - ring.FramesRead) + resampler.PendingInputFrames;
        Volatile.Write(ref lastFillFrames, fill);

        // Переполнение (после зависания рендера): плавно выходим и пересинхронизируемся
        if (fill > target + (AudioFormat.SampleRate * 60 / 1000))
        {
            Interlocked.Increment(ref overflows);
            resampler.Process(output, 1.0);
            FadeOutTail(output, frames);
            Volatile.Write(ref resyncRequested, 1);
            return true;
        }

        var ratio = drift.Update(fill - target, frames);
        var need = resampler.InputFramesNeeded(frames, ratio);
        var have = ring.AvailableFrames;
        if (have < need)
        {
            // Недогрузка: отдаём что есть, дополняем тишиной, плавно гасим и ждём заполнения
            Interlocked.Increment(ref underruns);
            Feed(have);
            resampler.WriteSilence(need - have);
            resampler.Process(output, ratio);
            FadeOutTail(output, frames);
            Volatile.Write(ref resyncRequested, 1);
            return true;
        }

        Feed(need);
        resampler.Process(output, ratio);

        if (fadeInLeft > 0)
        {
            var position = FadeInFrames - fadeInLeft;
            var done = Fade.FadeIn(output, AudioFormat.Channels, position, FadeInFrames);
            fadeInLeft = Math.Max(0, fadeInLeft - done);
        }

        return true;
    }

    private static void FadeOutTail(Span<float> output, int frames)
    {
        Fade.FadeOut(output, AudioFormat.Channels, 0, Math.Min(frames, FadeOutFrames));
        if (frames > FadeOutFrames)
            output[(FadeOutFrames * AudioFormat.Channels)..].Clear();
    }

    private void Feed(int frames)
    {
        while (frames > 0)
        {
            var chunk = Math.Min(frames, ringScratch.Length / AudioFormat.Channels);
            var got = ring.Read(ringScratch.AsSpan(0, chunk * AudioFormat.Channels));
            if (got == 0)
                return;
            resampler.Write(ringScratch.AsSpan(0, got * AudioFormat.Channels));
            frames -= got;
        }
    }

    private bool TryReadStamp(out long written, out long ticks, out int packetFrames)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var seq1 = Volatile.Read(ref stampSeq);
            if ((seq1 & 1) != 0)
            {
                Thread.SpinWait(8);
                continue;
            }

            written = Volatile.Read(ref stampFrames);
            ticks = Volatile.Read(ref stampTicks);
            packetFrames = Volatile.Read(ref stampPacketFrames);
            if (Volatile.Read(ref stampSeq) == seq1)
                return true;
        }

        written = 0;
        ticks = 0;
        packetFrames = 0;
        return false;
    }
}
