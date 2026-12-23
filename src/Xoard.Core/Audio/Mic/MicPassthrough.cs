using System.Diagnostics;
using System.Runtime.CompilerServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Xoard.Core.Audio.Buffers;
using Xoard.Core.Audio.Dsp;
using Xoard.Core.Audio.Output;

namespace Xoard.Core.Audio.Mic;

/// <summary>
/// Передача голоса с микрофона в виртуальные микрофоны: в VB-CABLE (<see cref="MixInto"/>) и во второй
/// кабель для туннелей (<see cref="Second"/>). У каждого кабеля свои часы, поэтому и свой
/// <see cref="ClockBridge"/>: поток захвата пишет в оба, поток рендера каждого кабеля читает свой.
/// Подключение/отключение источника и обработка пакета взаимно исключены (<see cref="captureGate"/>):
/// захват, который не остановился вовремя и был брошен, не может работать с подавителем шума
/// (память rnnoise.dll) одновременно со сбросом под новый микрофон.
/// Голос до моста проходит <see cref="VoiceProcessor"/> (шум, выравнивание громкости), после
/// громкости ползунка — свой ограничитель, чтобы громкий голос не хрипел и не давил звуки в шине.
/// </summary>
internal sealed class MicPassthrough : IBusSource
{
    private const int MaxBlockFrames = ClockBridge.MaxBlockFrames;

    private readonly VoiceOutput main;
    private readonly VoiceOutput second;
    private readonly VoiceProcessor voice;
    private readonly LevelMeter inputMeter = new();
    private readonly float[] captureScratch = new float[MaxBlockFrames * AudioFormat.Channels];
    private readonly float[] silence = new float[MaxBlockFrames * AudioFormat.Channels];
    private readonly Lock captureGate = new();
    private readonly Func<long> clock;
    private IVoiceTap? tap;

    private CaptureConverter? converter;    // меняет только управляющий поток при остановленном захвате
    private bool secondEnabled;             // второй кабель есть (под captureGate)
    private bool muted;
    private long discontinuities;
    private long packets;

    public MicPassthrough(int targetFillMs = 30, int rampMs = 20)
        : this(targetFillMs, rampMs, Stopwatch.GetTimestamp, Stopwatch.Frequency, RnNoise.TryCreate())
    {
    }

    /// <summary>
    /// Конструктор для тестов: собственные часы (тики) вместо <see cref="Stopwatch"/> и свой подавитель
    /// шума (null — голос без обработки).
    /// </summary>
    internal MicPassthrough(int targetFillMs, int rampMs, Func<long> clock, long ticksPerSecond, IVoiceDenoiser? denoiser = null)
    {
        this.clock = clock;
        main = new VoiceOutput(this, new ClockBridge(targetFillMs, clock, ticksPerSecond), rampMs);
        second = new VoiceOutput(this, new ClockBridge(targetFillMs, clock, ticksPerSecond), rampMs);
        voice = new VoiceProcessor(denoiser);
    }

    /// <summary>Целевое заполнение буфера (задержка), мс.</summary>
    public int TargetFillMs
    {
        get => main.Bridge.TargetFillMs;
        set
        {
            main.Bridge.TargetFillMs = value;
            second.Bridge.TargetFillMs = value;
        }
    }

    /// <summary>Голос для второго кабеля (туннели).</summary>
    public IBusSource Second => second;

    /// <summary>
    /// Второй кабель есть — голос пишется и для него (управляющий поток). Без читателя мост только копил
    /// бы старый звук.
    /// </summary>
    public bool SecondEnabled
    {
        get => secondEnabled;
        set
        {
            lock (captureGate)
            {
                if (value == secondEnabled)
                    return;
                secondEnabled = value;
                second.Bridge.Restart();
            }
        }
    }

    /// <summary>Источник подключён (захват идёт).</summary>
    public bool IsAttached => Volatile.Read(ref converter) is not null;

    public long Underruns => main.Bridge.Underruns;

    public long Overflows => main.Bridge.Overflows;

    public long Resyncs => main.Bridge.Resyncs;

    public long Discontinuities => Interlocked.Read(ref discontinuities);

    public long DroppedFrames => main.Bridge.DroppedFrames;

    public long Packets => Interlocked.Read(ref packets);

    /// <summary>Тик последнего пакета (часы движка, обычно <see cref="Stopwatch.GetTimestamp"/>), 0 — ещё не было.</summary>
    public long LastPacketTicks => main.Bridge.LastPacketTicks;

    public double DriftPpm => main.Bridge.DriftPpm;

    public bool Locked => main.Bridge.Locked;

    public double FillMs => main.Bridge.FillMs;

    public LevelMeter InputMeter => inputMeter;

    public LevelMeter OutputMeter => main.Meter;

    /// <summary>Шумоподавление доступно (rnnoise.dll загрузилась).</summary>
    public bool VoiceProcessingAvailable => voice.Available;

    /// <summary>Текущее усиление выравнивания голоса, дБ.</summary>
    public float VoiceGainDb => voice.GainDb;

    /// <summary>Шумоподавление и выравнивание громкости голоса. Можно звать с любого потока.</summary>
    public void SetVoiceProcessing(bool noiseSuppression, bool autoLevel, bool gatePauses) => voice.Configure(noiseSuppression, autoLevel, gatePauses);

    /// <summary>Кому отдавать обработанный голос для записи (null — никому). Можно менять с любого потока.</summary>
    public IVoiceTap? Tap
    {
        get => Volatile.Read(ref tap);
        set => Volatile.Write(ref tap, value);
    }

    /// <summary>Громкость голоса (линейная) и мягкое выключение. Можно звать с любого потока.</summary>
    public void SetGain(float linear, bool isMuted)
    {
        Volatile.Write(ref muted, isMuted);
        main.SetGain(isMuted ? 0f : linear);
        second.SetGain(isMuted ? 0f : linear);
    }

    /// <summary>
    /// Подключает новый источник (управляющий поток, захват ещё не запущен).
    /// <paramref name="ppmHint"/> — известный дрейф этой пары устройств для быстрого захвата;
    /// <paramref name="deviceId"/> — микрофон (для того же микрофона выравнивание помнит его громкость).
    /// </summary>
    public void Attach(WaveFormat captureFormat, MicChannelMode mode, double ppmHint = 0, string? deviceId = null)
    {
        lock (captureGate)
        {
            voice.Reset(deviceId);
            // Захват остановлен — счётчик записи стабилен; всё до него читатель выбросит
            main.Bridge.Restart(ppmHint);
            second.Bridge.Restart();
            Volatile.Write(ref converter, new CaptureConverter(captureFormat, mode));
        }
    }

    /// <summary>Отключает источник (после остановки захвата).</summary>
    public void Detach()
    {
        lock (captureGate)
        {
            Volatile.Write(ref converter, null);
            RequestResync();
        }
    }

    /// <summary>Запросить пересинхронизацию (тихий перезапуск буфера).</summary>
    public void RequestResync()
    {
        main.Bridge.RequestResync();
        second.Bridge.RequestResync();
    }

    /// <summary>Поток захвата: пакет от WASAPI.</summary>
    public void OnPacket(ReadOnlySpan<byte> data, AudioClientBufferFlags flags)
    {
        var now = clock();
        lock (captureGate)
            ProcessPacket(now, data, flags);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private void ProcessPacket(long now, ReadOnlySpan<byte> data, AudioClientBufferFlags flags)
    {
        var conv = Volatile.Read(ref converter);
        if (conv is null)
            return;

        if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
            Interlocked.Increment(ref discontinuities);

        var totalFrames = conv.FramesIn(data.Length);
        var silent = (flags & AudioClientBufferFlags.Silent) != 0;
        var offsetBytes = 0;
        var remaining = totalFrames;
        while (remaining > 0)
        {
            var frames = Math.Min(remaining, MaxBlockFrames);
            var dest = captureScratch.AsSpan(0, frames * AudioFormat.Channels);
            if (silent)
                dest.Clear();
            else
                conv.Convert(data.Slice(offsetBytes, frames * conv.BytesPerFrame), dest);

            inputMeter.Process(dest);
            voice.Process(dest);
            if (Volatile.Read(ref tap) is { } voiceTap)
                voiceTap.OnVoice(Volatile.Read(ref muted) ? silence.AsSpan(0, dest.Length) : dest, voice.Available ? VoiceProcessor.LatencyFrames : 0);
            main.Bridge.Write(dest);
            if (secondEnabled)
                second.Bridge.Write(dest);

            offsetBytes += frames * conv.BytesPerFrame;
            remaining -= frames;
        }

        // Публикуем штамп: сколько записано и когда пришёл пакет
        main.Bridge.Stamp(now, totalFrames);
        if (secondEnabled)
            second.Bridge.Stamp(now, totalFrames);
        Interlocked.Increment(ref packets);
    }

    /// <summary>Поток рендера VB-CABLE: подмешать голос в блок шины.</summary>
    public void MixInto(Span<float> bus) => main.MixInto(bus);

    /// <summary>Голос на пути в один кабель: мост, громкость, ограничитель, индикатор (поток рендера этого кабеля).</summary>
    private sealed class VoiceOutput(MicPassthrough owner, ClockBridge bridge, int rampMs) : IBusSource
    {
        private readonly SmoothedGain gain = SmoothedGain.FromMilliseconds(rampMs, 1f);
        private readonly BusLimiter limiter = new(BusLimiter.DefaultCeilingDb, BusLimiter.DefaultLookaheadMs, releaseMs: 60f);
        private readonly float[] scratch = new float[MaxBlockFrames * AudioFormat.Channels];

        public ClockBridge Bridge { get; } = bridge;

        public LevelMeter Meter { get; } = new();

        public void SetGain(float linear) => gain.SetTarget(linear);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public void MixInto(Span<float> bus)
        {
            if (!owner.IsAttached)
                return;
            var frames = Math.Min(bus.Length / AudioFormat.Channels, MaxBlockFrames);
            var output = scratch.AsSpan(0, frames * AudioFormat.Channels);
            if (!Bridge.Read(output))
                return;
            gain.Apply(output);
            limiter.Process(output);
            Meter.Process(output);
            SampleOps.Add(output, bus[..output.Length]);
        }
    }
}
