using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RoundAudio;

internal sealed record HeadphoneCurve(double Gain, double[] Bands)
{
    public static readonly int[] Frequencies = [31, 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];
    public static readonly Dictionary<string, double[]> Presets = new()
    {
        ["Flat"] = new double[10],
        ["Crisp"] = [-1, -1, -1, -2, -1, 0, 2, 3, 2, 1],
        ["Bass"] = [4, 5, 4, 1, 0, 0, 0, 0, 1, 0],
        ["Footsteps"] = [-4, -4, -3, -2, 0, 1, 3, 3, 1, 0],
        ["Warm"] = [2, 3, 2, 1, 0, 0, -1, -1, -1, 0]
    };
}

internal sealed class StereoEqualizer(ISampleProvider source, HeadphoneCurve initial) : ISampleProvider
{
    private HeadphoneCurve curve = initial;
    private HeadphoneCurve? active;
    private readonly BiQuadFilter[,] filters = new BiQuadFilter[2, 10];
    private readonly bool[] enabled = new bool[10];
    private float gain = 1, limiter = 1;
    private readonly float release = 1 - MathF.Exp(-1f / (.09f * source.WaveFormat.SampleRate));
    public WaveFormat WaveFormat => source.WaveFormat;
    public void Update(HeadphoneCurve value) => Volatile.Write(ref curve, value);

    public int Read(float[] buffer, int offset, int count)
    {
        var next = Volatile.Read(ref curve);
        if (next != active)
        {
            int rate = WaveFormat.SampleRate;
            for (int i = 0; i < 10; i++)
            {
                float db = (float)next.Bands[i];
                enabled[i] = db != 0 && HeadphoneCurve.Frequencies[i] < rate * .49;
                if (enabled[i] && (active == null || active.Bands[i] != db))
                    for (int channel = 0; channel < 2; channel++)
                        filters[channel,i] = BiQuadFilter.PeakingEQ(rate, HeadphoneCurve.Frequencies[i], 1.4f, db);
            }
            gain = LiveMix.Db((float)next.Gain);
            active = next;
        }
        int read = source.Read(buffer, offset, count);
        for (int index = offset; index + 1 < offset + read; index += 2)
        {
            float l = buffer[index], r = buffer[index + 1];
            for (int band = 0; band < 10; band++)
                if (enabled[band])
                {
                    l = filters[0,band].Transform(l);
                    r = filters[1,band].Transform(r);
                }
            l *= gain;
            r *= gain;
            float peak = Math.Max(Math.Abs(l), Math.Abs(r));
            limiter = Math.Min(limiter + (1 - limiter) * release, peak > .98f ? .98f / peak : 1);
            buffer[index] = l * limiter;
            buffer[index + 1] = r * limiter;
        }
        return read;
    }
}

// Loop back the installed virtual playback endpoint and keep the stereo image intact.
internal sealed class PcPlayback : IDisposable
{
    private MMDevice? bus, headphones;
    private FastLoopback? capture;
    private WasapiOut? output;
    private StereoEqualizer? eq;
    private volatile bool disposed;
    private volatile string? fault;
    public string? Fault => fault;
    public void Update(HeadphoneCurve curve) => eq?.Update(curve);
    public void Start(string busId, string headphoneId, HeadphoneCurve curve)
    {
        if (busId == headphoneId) throw new InvalidOperationException("Choose a separate playback bus and headset.");
        using var devices = new MMDeviceEnumerator();
        bus = devices.GetDevice(busId);
        headphones = devices.GetDevice(headphoneId);
        var stereo = new StereoBuffer();
        capture = new FastLoopback(bus) { WaveFormat = stereo.WaveFormat };
        capture.DataAvailable += (_, e) => stereo.Write(System.Runtime.InteropServices.MemoryMarshal.Cast<byte,float>(e.Buffer.AsSpan(0, e.BytesRecorded)));
        capture.RecordingStopped += (_, _) => { if (!disposed) fault = "PC audio input disconnected."; };
        eq = new StereoEqualizer(stereo, curve);
        output = new WasapiOut(headphones, AudioClientShareMode.Shared, true, 35);
        output.PlaybackStopped += (_, _) => { if (!disposed) fault = "Headset playback disconnected."; };
        output.Init(eq.ToWaveProvider());
        capture.StartRecording();
        output.Play();
    }

    public void Dispose()
    {
        disposed = true;
        try { capture?.Dispose(); }
        finally { try { output?.Dispose(); } finally { bus?.Dispose(); headphones?.Dispose(); } }
    }
}

internal sealed class FastLoopback(MMDevice device) : WasapiCapture(device, true, 20)
{
    protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
        AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}

internal sealed class StereoBuffer : ISampleProvider
{
    private const int Capacity = 9600, Target = 1200;
    private readonly float[] ring = new float[2 * Capacity];
    private int first, length;
    private double fraction;
    private bool playing;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public void Write(ReadOnlySpan<float> values)
    {
        lock (ring)
        {
            if (values.Length > ring.Length) values = values[^ring.Length..];
            int frames = values.Length / 2;
            int overflow = Math.Max(0, length + frames - Capacity);
            first = (first + overflow) % Capacity;
            length -= overflow;
            int end = ((first + length) % Capacity) * 2;
            int part = Math.Min(frames * 2, ring.Length - end);
            values[..part].CopyTo(ring.AsSpan(end));
            values[part..(frames * 2)].CopyTo(ring);
            length += frames;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (ring)
        {
            playing |= length >= Target;
            double step = 1 + Math.Clamp((length - Target) / (double)(Target * 400), -.002, .002);
            int i = 0;
            while (playing && i + 1 < count && length >= 2)
            {
                int a = first * 2, b = ((first + 1) % Capacity) * 2;
                for (int c = 0; c < 2; c++)
                    buffer[offset + i++] = ring[a+c] + (float)fraction * (ring[b+c] - ring[a+c]);
                fraction += step;
                int consumed = (int)fraction;
                fraction -= consumed;
                first = (first + consumed) % Capacity;
                length -= consumed;
            }
            if (i < count) { Array.Clear(buffer, offset+i, count-i); playing = false; fraction = 0; }
            return count;
        }
    }
}
