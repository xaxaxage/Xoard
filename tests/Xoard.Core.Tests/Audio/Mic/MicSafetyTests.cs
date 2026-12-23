using NAudio.CoreAudioApi;
using NAudio.Wave;
using Xoard.Core.Audio;
using Xoard.Core.Audio.Mic;

namespace Xoard.Core.Tests.Audio.Mic;

/// <summary>
/// Подавитель шума — чужая память (rnnoise.dll): с ним не должны работать два потока сразу, и в него
/// не должны попадать NaN и бесконечности.
/// </summary>
public sealed class MicSafetyTests
{
    /// <summary>Подавитель, который замечает, если его сбрасывают посреди обработки кадра.</summary>
    private sealed class WatchfulDenoiser : IVoiceDenoiser
    {
        private int inside;

        public int Overlaps;

        public int Frames;

        public float MaxAbsInput;

        public bool SawNonFinite;

        public float Process(ReadOnlySpan<float> input, Span<float> output)
        {
            Interlocked.Exchange(ref inside, 1);
            foreach (var x in input[..RnNoise.FrameSize])
            {
                if (!float.IsFinite(x))
                    SawNonFinite = true;
                MaxAbsInput = Math.Max(MaxAbsInput, Math.Abs(x));
            }

            Thread.SpinWait(200);
            input[..RnNoise.FrameSize].CopyTo(output);
            Frames++;
            Interlocked.Exchange(ref inside, 0);
            return 1f;
        }

        public void Reset()
        {
            if (Volatile.Read(ref inside) != 0)
                Interlocked.Increment(ref Overlaps);
        }
    }

    private static byte[] Packet(int frames, float value)
    {
        var samples = new float[frames * 2];
        Array.Fill(samples, value);
        var bytes = new byte[samples.Length * sizeof(float)];
        Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    [Fact]
    public async Task Reattaching_while_an_abandoned_capture_still_sends_packets_never_overlaps_the_denoiser()
    {
        var denoiser = new WatchfulDenoiser();
        var mic = new MicPassthrough(30, 20, () => 0, 1000, denoiser);
        var format = WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, 2);
        mic.Attach(format, MicChannelMode.Average);
        var packet = Packet(480, 0.1f);

        const int packets = 2000;
        var done = false;
        var capture = Task.Run(() =>
        {
            for (var i = 0; i < packets; i++)
                mic.OnPacket(packet, AudioClientBufferFlags.None);
            Volatile.Write(ref done, true);
        }, TestContext.Current.CancellationToken);
        var control = Task.Run(() =>
        {
            while (!Volatile.Read(ref done))
            {
                mic.Attach(format, MicChannelMode.Average, deviceId: "другой");
                Thread.Sleep(0);   // дать захвату взять блокировку
            }
        }, TestContext.Current.CancellationToken);
        await Task.WhenAll(capture, control);

        Assert.Equal(packets, denoiser.Frames);
        Assert.Equal(0, denoiser.Overlaps);
    }

    [Fact]
    public void Broken_samples_from_the_driver_do_not_reach_the_denoiser()
    {
        var denoiser = new WatchfulDenoiser();
        var mic = new MicPassthrough(30, 20, () => 0, 1000, denoiser);
        mic.Attach(WaveFormat.CreateIeeeFloatWaveFormat(AudioFormat.SampleRate, 2), MicChannelMode.Average);

        foreach (var value in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 1e30f, 0.5f })
            mic.OnPacket(Packet(960, value), AudioClientBufferFlags.None);

        Assert.True(denoiser.Frames >= 9);
        Assert.False(denoiser.SawNonFinite);
        Assert.True(denoiser.MaxAbsInput <= 4 * 32768f, $"самый большой отсчёт: {denoiser.MaxAbsInput}");
    }
}
