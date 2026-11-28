using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.IO;
using System.Threading;

namespace RoundAudio;

internal sealed class CaptureBuffer : ISampleProvider
{
    public const int Rate = 48000;
    private const int Target = Rate * 30 / 1000;
    private readonly float[] ring = new float[Rate / 5];
    private int start;
    private int length;
    private double phase;
    private bool primed;

    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1);

    public void Write(ReadOnlySpan<float> input)
    {
        lock (ring)
        {
            if (input.Length >= ring.Length)
            {
                input[^Target..].CopyTo(ring);
                start = 0;
                length = Target;
                phase = 0;
                return;
            }

            if (length + input.Length > ring.Length)
                Consume(length - Math.Min(length, Target));
            int end = (start + length) % ring.Length;
            int first = Math.Min(input.Length, ring.Length - end);
            input[..first].CopyTo(ring.AsSpan(end));
            input[first..].CopyTo(ring);
            length += input.Length;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (ring)
        {
            primed |= length >= Target;
            int written = 0;
            if (primed)
            {
                // The microphone and playback device have independent sample clocks.
                double step = 1 + Math.Clamp((length - Target) / (double)(Target * 100), -0.007, 0.007);
                while (written < count && length >= 2)
                {
                    float first = ring[start];
                    float second = ring[(start + 1) % ring.Length];
                    buffer[offset + written++] = (float)(first + (second - first) * phase);
                    phase += step;
                    int whole = (int)phase;
                    Consume(whole);
                    phase -= whole;
                }
                if (written < count)
                {
                    primed = false;
                    phase = 0;
                }
            }
            Array.Clear(buffer, offset + written, count - written);
            return count;
        }
    }

    private void Consume(int count)
    {
        start = (start + count) % ring.Length;
        length -= count;
    }
}

internal sealed record MixControls(float Gain, float Warmth, float Clarity, float Pitch,
    float Gate, float Compression, float PadLevel, bool Mute, bool MonitorMic, bool MonitorPads,
    float Bass, float Treble, bool Robot = false, float Drive = 0, float Crush = 0, float LowCut = 20,
    float HighCut = 20, float MicBass = 0, float EchoMix = 0, float EchoTime = 250, float EchoFeedback = 35,
    float ReverbMix = 0, float ReverbSize = 60)
{
    // Values come from settings.json, so clamp them to the slider ranges.
    public static MixControls From(MixerSettings s) => new(
        (float)s.Gain, (float)s.Warmth, (float)s.Clarity, (float)s.Pitch,
        (float)s.Gate, (float)s.Compression, (float)s.PadLevel, s.MuteMic,
        s.MonitorMic, s.MonitorPads, (float)s.Bass, (float)s.Treble, s.Robot,
        C(s.MicDrive, 0, 100), C(s.MicCrush, 0, 100), C(s.MicLowCut, 20, 1000), C(s.MicHighCut, 1, 20),
        C(s.MicBass, 0, 18), C(s.MicEchoMix, 0, 100), C(s.MicEchoTime, 40, 1000), C(s.MicEchoFeedback, 0, 90),
        C(s.MicReverbMix, 0, 100), C(s.MicReverbSize, 0, 100));

    private static float C(double value, double min, double max) =>
        (float)Math.Clamp(double.IsFinite(value) ? value : min, min, max);
}

internal sealed class ClipBank
{
    private readonly float[]?[] clips = new float[MixerSettings.PadCount][];
    private readonly int[] trigger = new int[MixerSettings.PadCount];
    private int allStop;

    public void Set(int pad, float[]? samples) => Volatile.Write(ref clips[pad], samples);
    public float[]? Get(int pad) => Volatile.Read(ref clips[pad]);
    public void Trigger(int pad) => Interlocked.Exchange(ref trigger[pad], 1);
    public bool Triggered(int pad) => Interlocked.Exchange(ref trigger[pad], 0) == 1;
    public void Stop()
    {
        for (int pad = 0; pad < trigger.Length; pad++)
            Interlocked.Exchange(ref trigger[pad], 0);
        Interlocked.Exchange(ref allStop, 1);
    }
    public bool Stopped() => Interlocked.Exchange(ref allStop, 0) == 1;

    public const int MaxSeconds = 600;

    public static float[] Decode(string path)
    {
        using var reader = new AudioFileReader(path);
        if (reader.TotalTime > TimeSpan.FromSeconds(MaxSeconds + 1))
            throw new InvalidDataException("Choose a clip that is 10 minutes or shorter.");

        ISampleProvider input = reader;
        if (input.WaveFormat.Channels == 1)
            input = new MonoToStereoSampleProvider(input);
        else if (input.WaveFormat.Channels > 2) // surround: keep front left / right
            input = new MultiplexingSampleProvider([input], 2);
        if (input.WaveFormat.SampleRate != CaptureBuffer.Rate)
            input = new WdlResamplingSampleProvider(input, CaptureBuffer.Rate);

        // Read straight into one array sized from the file's length: a 10-minute song is 230 MB.
        const long limit = (long)(MaxSeconds + 1) * CaptureBuffer.Rate * 2;
        var samples = new float[(int)Math.Min(limit, (long)(reader.TotalTime.TotalSeconds * CaptureBuffer.Rate * 2) + 16384)];
        int filled = 0, read;
        while (true)
        {
            if (filled == samples.Length)
            {
                if (samples.Length >= limit) throw new InvalidDataException("Choose a clip that is 10 minutes or shorter.");
                Array.Resize(ref samples, (int)Math.Min(limit, samples.Length + samples.Length / 4 + 16384));
            }
            if ((read = input.Read(samples, filled, samples.Length - filled)) <= 0) break;
            filled += read;
        }
        if (filled == 0)
            throw new InvalidDataException("This clip contains no audio.");
        Array.Resize(ref samples, filled & ~1);
        return samples;
    }
}

internal sealed class HeadsetTone
{
    private BiQuadFilter bassLeft = null!, bassRight = null!, trebleLeft = null!, trebleRight = null!;
    private float bass = float.NaN, treble = float.NaN, headroom = 1;

    public void Configure(float newBass, float newTreble)
    {
        if (bass != newBass)
        {
            bass = newBass;
            bassLeft = BiQuadFilter.LowShelf(CaptureBuffer.Rate, 120, 0.7f, bass);
            bassRight = BiQuadFilter.LowShelf(CaptureBuffer.Rate, 120, 0.7f, bass);
        }
        if (treble != newTreble)
        {
            treble = newTreble;
            trebleLeft = BiQuadFilter.HighShelf(CaptureBuffer.Rate, 5000, 0.7f, treble);
            trebleRight = BiQuadFilter.HighShelf(CaptureBuffer.Rate, 5000, 0.7f, treble);
        }
        headroom = LiveMix.Db(-Math.Max(0, bass) - Math.Max(0, treble));
    }

    public float Left(float sample) => trebleLeft.Transform(bassLeft.Transform(sample)) * headroom;
    public float Right(float sample) => trebleRight.Transform(bassRight.Transform(sample)) * headroom;
}

internal sealed class LiveMix(ISampleProvider microphone, ClipBank bank, MixControls initial,
    bool headsetOnly, BufferedWaveProvider? monitor) : ISampleProvider
{
    private readonly BiQuadFilter highPass = BiQuadFilter.HighPassFilter(CaptureBuffer.Rate, 75, 0.707f);
    private readonly HeadsetTone headsetTone = new();
    private SmbPitchShifter? pitchShifter;
    private bool pitchActive;
    private RvcVoice? aiVoice;
    public void SetAiVoice(RvcVoice? voice) => Volatile.Write(ref aiVoice, voice);
    private BiQuadFilter? warmth, clarity;
    private float lastWarmth = float.NaN, lastClarity = float.NaN;
    private float envelope, gateSmooth = 1;
    private float[] micBlock = new float[8192];
    private float[] monitorBlock = new float[16384];
    private byte[] monitorBytes = new byte[16384 * sizeof(float)];
    private readonly int[] positions = Enumerable.Repeat(-1, MixerSettings.PadCount).ToArray();
    private readonly float[]?[] voices = new float[MixerSettings.PadCount][];
    private MixControls controls = initial;
    private float peak, robotPhase;
    private BiQuadFilter? fxLowCut, fxHighCut, fxBass;
    private float lastLowCut = float.NaN, lastHighCut = float.NaN, lastMicBass = float.NaN;
    private readonly float[] echo = new float[CaptureBuffer.Rate];
    private int echoAt, crushCount;
    private float crushHeld;
    private readonly TrackFx.Reverb reverb = new(0);
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(CaptureBuffer.Rate, 2);
    public float Peak => Volatile.Read(ref peak);
    public void SetControls(MixControls value) => Volatile.Write(ref controls, value);
    public static float Db(float db) => MathF.Pow(10, db / 20);

    public int Read(float[] buffer, int offset, int count)
    {
        if (count == 0)
            return 0;
        int frames = count / 2;
        if (micBlock.Length < frames)
            Array.Resize(ref micBlock, frames);
        if (monitorBlock.Length < count)
            Array.Resize(ref monitorBlock, count);

        var c = Volatile.Read(ref controls);
        microphone.Read(micBlock, 0, frames);
        if (Volatile.Read(ref aiVoice) is { } ai)
            ai.Process(micBlock.AsSpan(0, frames)); // AI voice has its own pitch control
        else if (c.Pitch != 0)
        {
            if (!pitchActive)
                pitchShifter = new SmbPitchShifter();
            pitchActive = true;
            pitchShifter!.PitchShift(MathF.Pow(2, c.Pitch / 12), frames, 1024, 4, CaptureBuffer.Rate, micBlock);
        }
        else
            pitchActive = false;

        ConfigureTone(c);
        if (bank.Stopped())
        {
            Array.Fill(positions, -1);
            Array.Clear(voices);
        }
        for (int pad = 0; pad < positions.Length; pad++)
        {
            float[]? clip = bank.Get(pad);
            if (bank.Triggered(pad) && clip is not null)
            {
                voices[pad] = clip;
                positions[pad] = 0;
            }
            if (!ReferenceEquals(clip, voices[pad]))
            {
                voices[pad] = null;
                positions[pad] = -1;
            }
        }

        float micGain = Db(c.Gain);
        float gateThreshold = Db(-65 + c.Gate * 0.35f);
        float compressorThreshold = Db(-12 - c.Compression * 0.18f);
        float padGain = Db(c.PadLevel);
        float driveK = 1 + c.Drive / 100 * 29, driveNorm = MathF.Tanh(driveK);
        float crushLevels = MathF.Pow(2, 16 - c.Crush / 100 * 13);
        int crushHold = 1 + (int)(c.Crush / 100 * 15);
        int echoDelay = Math.Clamp((int)(c.EchoTime / 1000 * CaptureBuffer.Rate), 1, echo.Length - 1);
        float echoFeedback = c.EchoFeedback / 100, echoMix = c.EchoMix / 100;
        float reverbMix = c.ReverbMix / 100, reverbSize = c.ReverbSize / 100;
        float blockPeak = 0;
        for (int frame = 0; frame < frames; frame++)
        {
            float mic = clarity!.Transform(warmth!.Transform(highPass.Transform(micBlock[frame]))) * micGain;
            envelope = Math.Max(Math.Abs(mic), envelope * 0.99935f);
            float gateTarget = c.Gate <= 0 || envelope >= gateThreshold ? 1 : 0;
            gateSmooth += (gateTarget - gateSmooth) * (gateTarget > gateSmooth ? 0.016f : 0.00032f);
            float compression = c.Compression <= 0 || envelope <= compressorThreshold
                ? 1
                : MathF.Pow(compressorThreshold / envelope, c.Compression * 0.008f);
            mic = c.Mute ? 0 : mic * gateSmooth * compression;
            if (c.Robot)
            {
                mic *= .35f + .65f * MathF.Sin(robotPhase);
                robotPhase += 2 * MathF.PI * 76 / CaptureBuffer.Rate;
                if (robotPhase >= 2 * MathF.PI) robotPhase -= 2 * MathF.PI;
            }
            if (fxLowCut is not null) mic = fxLowCut.Transform(mic);
            if (fxHighCut is not null) mic = fxHighCut.Transform(mic);
            if (fxBass is not null) mic = fxBass.Transform(mic);
            if (c.Drive > 0) mic = MathF.Tanh(mic * driveK) / driveNorm;
            if (c.Crush > 0)
            {
                if (++crushCount >= crushHold) { crushCount = 0; crushHeld = MathF.Round(mic * crushLevels) / crushLevels; }
                mic = crushHeld;
            }
            // The echo line always runs so turning it on never replays stale audio.
            float delayed = echo[(echoAt - echoDelay + echo.Length) % echo.Length];
            echo[echoAt] = mic + delayed * echoFeedback;
            if (++echoAt == echo.Length) echoAt = 0;
            mic += delayed * echoMix;
            if (reverbMix > 0) mic += reverb.Run(mic, reverbSize) * reverbMix;
            if (c.Mute) mic = 0; // also cuts echo and reverb tails the moment you mute
            blockPeak = Math.Max(blockPeak, Math.Abs(mic));
            float left = 0, right = 0;
            for (int pad = 0; pad < positions.Length; pad++)
            {
                int at = positions[pad];
                if (at < 0)
                    continue;
                var clip = voices[pad]!;
                left += clip[at] * padGain;
                right += clip[at + 1] * padGain;
                positions[pad] = at + 3 < clip.Length ? at + 2 : -1;
            }

            int index = frame * 2;
            if (headsetOnly || monitor is not null)
            {
                float monitorMic = c.MonitorMic ? mic * 0.5f : 0;
                float monitorLeft = c.MonitorPads ? left : 0;
                float monitorRight = c.MonitorPads ? right : 0;
                monitorBlock[index] = Limit(headsetTone.Left(monitorMic + monitorLeft));
                monitorBlock[index + 1] = Limit(headsetTone.Right(monitorMic + monitorRight));
            }
            buffer[offset + index] = headsetOnly ? monitorBlock[index] : Limit(mic + left);
            buffer[offset + index + 1] = headsetOnly ? monitorBlock[index + 1] : Limit(mic + right);
        }
        Volatile.Write(ref peak, blockPeak);
        if (monitor is not null)
        {
            if (monitor.BufferedDuration.TotalMilliseconds > 100)
                monitor.ClearBuffer();
            int bytes = count * sizeof(float);
            if (monitorBytes.Length < bytes)
                Array.Resize(ref monitorBytes, bytes);
            Buffer.BlockCopy(monitorBlock, 0, monitorBytes, 0, bytes);
            monitor.AddSamples(monitorBytes, 0, bytes);
        }
        return count;
    }

    private void ConfigureTone(MixControls c)
    {
        if (lastWarmth != c.Warmth)
        {
            lastWarmth = c.Warmth;
            warmth = BiQuadFilter.PeakingEQ(CaptureBuffer.Rate, 190, 0.8f, c.Warmth);
        }
        if (lastClarity != c.Clarity)
        {
            lastClarity = c.Clarity;
            clarity = BiQuadFilter.PeakingEQ(CaptureBuffer.Rate, 3200, 1f, c.Clarity);
        }
        if (lastLowCut != c.LowCut)
        {
            lastLowCut = c.LowCut;
            fxLowCut = c.LowCut > 20 ? BiQuadFilter.HighPassFilter(CaptureBuffer.Rate, c.LowCut, 0.707f) : null;
        }
        if (lastHighCut != c.HighCut)
        {
            lastHighCut = c.HighCut;
            fxHighCut = c.HighCut < 20 ? BiQuadFilter.LowPassFilter(CaptureBuffer.Rate, c.HighCut * 1000, 0.707f) : null;
        }
        if (lastMicBass != c.MicBass)
        {
            lastMicBass = c.MicBass;
            fxBass = c.MicBass > 0 ? BiQuadFilter.LowShelf(CaptureBuffer.Rate, 110, 0.8f, c.MicBass) : null;
        }
        if (headsetOnly || monitor is not null)
            headsetTone.Configure(c.Bass, c.Treble);
    }

    private static float Limit(float value)
    {
        float magnitude = Math.Abs(value);
        return magnitude <= 0.85f
            ? value
            : MathF.CopySign(0.85f + 0.13f * (1 - MathF.Exp(-(magnitude - 0.85f) / 0.13f)), value);
    }
}


