using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace RoundAudio;

// One soundboard track's device chain. Rendered offline so the live mix never runs these effects.
internal sealed class TrackFx
{
    public double Volume { get; set; }          // dB
    public double Pan { get; set; }             // -100 left .. 100 right
    public double Speed { get; set; } = 100;    // %, tape style: changes pitch and length together
    public double Pitch { get; set; }           // semitones, keeps length
    public bool Reverse { get; set; }
    public double Start { get; set; }           // % of the source
    public double End { get; set; } = 100;      // % of the source
    public double FadeIn { get; set; }          // ms
    public double FadeOut { get; set; }         // ms
    public double LowCut { get; set; } = 20;    // Hz, 20 = off
    public double HighCut { get; set; } = 20;   // kHz, 20 = off
    public double Bass { get; set; }            // dB boost
    public double Drive { get; set; }           // %
    public double Crush { get; set; }           // %, bit and rate reduction
    public double EchoMix { get; set; }         // %
    public double EchoTime { get; set; } = 250; // ms
    public double EchoFeedback { get; set; } = 35; // %
    public double ReverbMix { get; set; }       // %
    public double ReverbSize { get; set; } = 60; // %

    public TrackFx Clone() => (TrackFx)MemberwiseClone();

    public bool IsNeutral => Volume == 0 && Pan == 0 && Speed == 100 && Pitch == 0 && !Reverse && Start == 0
        && End == 100 && FadeIn == 0 && FadeOut == 0 && LowCut <= 20 && HighCut >= 20 && Bass == 0 && Drive == 0
        && Crush == 0 && EchoMix == 0 && ReverbMix == 0;

    public static readonly (string Name, Action<TrackFx> Apply)[] Presets =
    [
        ("Slowed + reverb", f => { f.Speed = 80; f.ReverbMix = 45; f.ReverbSize = 80; f.HighCut = 12; }),
        ("Nightcore", f => { f.Speed = 130; }),
        ("Bass boosted", f => { f.Bass = 14; f.Drive = 35; f.Volume = -4; }),
        ("Ear destroyer", f => { f.Bass = 18; f.Drive = 100; f.Crush = 40; f.Volume = -6; }),
        ("Radio", f => { f.LowCut = 400; f.HighCut = 4; f.Drive = 25; }),
        ("Cave echo", f => { f.EchoMix = 45; f.EchoTime = 380; f.EchoFeedback = 55; f.ReverbMix = 30; }),
        ("Reversed", f => { f.Reverse = true; }),
        ("Chipmunk", f => { f.Pitch = 8; }),
        ("Demon", f => { f.Pitch = -10; f.ReverbMix = 25; f.Bass = 6; }),
    ];

    private const int Rate = CaptureBuffer.Rate;

    /// <summary>Renders interleaved 48 kHz stereo through the chain. Values come from settings.json, so clamp them.</summary>
    public static float[] Render(float[] source, TrackFx fx)
    {
        if (fx.IsNeutral) return source; // nothing to do: share the decoded clip instead of copying up to 230 MB
        int frames = source.Length / 2;
        double startPct = Math.Clamp(fx.Start, 0, 99.9), endPct = Math.Clamp(fx.End, startPct + 0.05, 100);
        int a = (int)(frames * startPct / 100), b = Math.Max(a + 1, (int)(frames * endPct / 100));
        b = Math.Min(b, frames);
        var x = source.AsSpan(a * 2, (b - a) * 2).ToArray();

        if (fx.Reverse)
            for (int i = 0, j = x.Length / 2 - 1; i < j; i++, j--)
            {
                (x[i * 2], x[j * 2]) = (x[j * 2], x[i * 2]);
                (x[i * 2 + 1], x[j * 2 + 1]) = (x[j * 2 + 1], x[i * 2 + 1]);
            }

        double speed = Math.Clamp(fx.Speed, 50, 200) / 100;
        if (speed != 1)
            x = ReadAll(new WdlResamplingSampleProvider(new ArraySource(x, (int)Math.Round(Rate * speed)), Rate));

        double pitch = Math.Clamp(fx.Pitch, -12, 12);
        if (pitch != 0)
        {
            const int fft = 4096, oversample = 4, latency = fft - fft / oversample;
            var padded = new float[x.Length + latency * 2];
            x.CopyTo(padded, 0);
            var shifted = ReadAll(new SmbPitchShiftingSampleProvider(new ArraySource(padded, Rate), fft, oversample,
                (float)Math.Pow(2, pitch / 12)));
            x = shifted.AsSpan(Math.Min(latency * 2, shifted.Length)).ToArray();
        }

        int body = x.Length / 2;
        Fade(x, body, fx.FadeIn, fx.FadeOut);

        double echoMix = Math.Clamp(fx.EchoMix, 0, 100) / 100, echoTime = Math.Clamp(fx.EchoTime, 40, 1000) / 1000;
        double feedback = Math.Clamp(fx.EchoFeedback, 0, 90) / 100;
        double reverbMix = Math.Clamp(fx.ReverbMix, 0, 100) / 100, size = Math.Clamp(fx.ReverbSize, 0, 100) / 100;
        double tail = 0;
        if (echoMix > 0)
            tail = echoTime * (feedback <= 0 ? 1 : Math.Min(40, Math.Log(0.001) / Math.Log(feedback)));
        if (reverbMix > 0)
            tail = Math.Max(tail, 0.6 + size * 2.6);
        tail = Math.Min(tail, 5);
        if (tail > 0)
            Array.Resize(ref x, x.Length + (int)(tail * Rate) * 2);

        float gain = LiveMix.Db((float)Math.Clamp(fx.Volume, -24, 12));
        float pan = (float)Math.Clamp(fx.Pan, -100, 100) / 100;
        float panLeft = pan > 0 ? 1 - pan : 1, panRight = pan < 0 ? 1 + pan : 1;
        double lowCut = Math.Clamp(fx.LowCut, 20, 1000), highCut = Math.Clamp(fx.HighCut, 1, 20);
        float bass = (float)Math.Clamp(fx.Bass, 0, 18);
        float drive = (float)Math.Clamp(fx.Drive, 0, 100) / 100, driveK = 1 + drive * 19, driveNorm = MathF.Tanh(driveK);
        float crush = (float)Math.Clamp(fx.Crush, 0, 100) / 100;
        float levels = MathF.Pow(2, 16 - crush * 12);
        int hold = 1 + (int)(crush * 15);

        var channels = new Channel[2];
        for (int ch = 0; ch < 2; ch++)
            channels[ch] = new Channel(lowCut, highCut, bass, (int)(echoTime * Rate), ch * 23);

        float[] held = new float[2];
        for (int i = 0; i < x.Length; i++)
        {
            int ch = i & 1;
            var c = channels[ch];
            float s = x[i];
            if (c.Low is not null) s = c.Low.Transform(s);
            if (c.High is not null) s = c.High.Transform(s);
            if (c.Shelf is not null) s = c.Shelf.Transform(s);
            if (drive > 0) s = MathF.Tanh(s * driveK) / driveNorm;
            if (crush > 0)
            {
                if ((i >> 1) % hold == 0) held[ch] = MathF.Round(s * levels) / levels;
                s = held[ch];
            }
            if (echoMix > 0)
            {
                float delayed = c.Echo[c.EchoAt];
                c.Echo[c.EchoAt] = s + delayed * (float)feedback;
                if (++c.EchoAt == c.Echo.Length) c.EchoAt = 0;
                s += delayed * (float)echoMix;
            }
            if (reverbMix > 0)
                s += c.Reverb.Run(s, (float)size) * (float)reverbMix;
            x[i] = s * gain * (ch == 0 ? panLeft : panRight);
        }

        // Drop silent tail left over from echo/reverb padding.
        int last = x.Length - 1;
        while (last > body * 2 && Math.Abs(x[last]) < 1e-4f) last--;
        return last + 1 == x.Length ? x : x.AsSpan(0, (last + 2) & ~1).ToArray();
    }

    private static void Fade(float[] x, int frames, double inMs, double outMs)
    {
        int fadeIn = Math.Min(frames, (int)(Math.Clamp(inMs, 0, 5000) * Rate / 1000));
        int fadeOut = Math.Min(frames, (int)(Math.Clamp(outMs, 0, 5000) * Rate / 1000));
        for (int f = 0; f < fadeIn; f++)
        {
            float g = (float)f / fadeIn;
            x[f * 2] *= g; x[f * 2 + 1] *= g;
        }
        for (int f = 0; f < fadeOut; f++)
        {
            int at = frames - 1 - f;
            float g = (float)f / fadeOut;
            x[at * 2] *= g; x[at * 2 + 1] *= g;
        }
    }

    private static float[] ReadAll(ISampleProvider input)
    {
        var output = new List<float>();
        var block = new float[16384];
        int read;
        while ((read = input.Read(block, 0, block.Length)) > 0)
            output.AddRange(block.AsSpan(0, read));
        if ((output.Count & 1) == 1) output.Add(0);
        return [.. output];
    }

    private sealed class ArraySource(float[] samples, int rate) : ISampleProvider
    {
        private int position;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        public int Read(float[] buffer, int offset, int count)
        {
            int n = Math.Min(count, samples.Length - position);
            Array.Copy(samples, position, buffer, offset, n);
            position += n;
            return n;
        }
    }

    private sealed class Channel
    {
        public readonly BiQuadFilter? Low, High, Shelf;
        public readonly float[] Echo;
        public int EchoAt;
        public readonly Reverb Reverb;

        public Channel(double lowCut, double highCut, float bass, int echoSamples, int spread)
        {
            if (lowCut > 20) Low = BiQuadFilter.HighPassFilter(Rate, (float)lowCut, 0.707f);
            if (highCut < 20) High = BiQuadFilter.LowPassFilter(Rate, (float)(highCut * 1000), 0.707f);
            if (bass > 0) Shelf = BiQuadFilter.LowShelf(Rate, 110, 0.8f, bass);
            Echo = new float[Math.Max(1, echoSamples)];
            Reverb = new Reverb(spread);
        }
    }

    // Freeverb-style: parallel damped combs into series allpasses.
    internal sealed class Reverb
    {
        private static readonly int[] CombSizes = [1116, 1188, 1277, 1356, 1422, 1491, 1557, 1617];
        private static readonly int[] AllpassSizes = [556, 441, 341, 225];
        private readonly float[][] combs, allpasses;
        private readonly int[] combAt, allpassAt;
        private readonly float[] store;

        public Reverb(int spread)
        {
            combs = CombSizes.Select(n => new float[(n + spread) * Rate / 44100]).ToArray();
            allpasses = AllpassSizes.Select(n => new float[(n + spread) * Rate / 44100]).ToArray();
            combAt = new int[combs.Length];
            allpassAt = new int[allpasses.Length];
            store = new float[combs.Length];
        }

        public float Run(float input, float size)
        {
            float feedback = 0.7f + size * 0.28f, damp = 0.25f, x = input * 0.015f, sum = 0;
            for (int i = 0; i < combs.Length; i++)
            {
                var buf = combs[i];
                float y = buf[combAt[i]];
                store[i] = y * (1 - damp) + store[i] * damp;
                buf[combAt[i]] = x + store[i] * feedback;
                if (++combAt[i] == buf.Length) combAt[i] = 0;
                sum += y;
            }
            for (int i = 0; i < allpasses.Length; i++)
            {
                var buf = allpasses[i];
                float b = buf[allpassAt[i]];
                buf[allpassAt[i]] = sum + b * 0.5f;
                if (++allpassAt[i] == buf.Length) allpassAt[i] = 0;
                sum = b - sum;
            }
            return sum * 3;
        }
    }

    /// <summary>Run with RoundAudio.exe --selftest; exit code 0 means every check passed.</summary>
    public static int SelfTest()
    {
        var tone = new float[Rate * 2];
        for (int f = 0; f < Rate; f++) tone[f * 2] = tone[f * 2 + 1] = 0.5f * MathF.Sin(2 * MathF.PI * 440 * f / Rate);
        int Frames(TrackFx fx) => Render(tone, fx).Length / 2;
        bool Near(int value, int target) => Math.Abs(value - target) < target / 50 + 64;
        var checks = new (string Name, bool Ok)[]
        {
            ("neutral keeps length", Render(tone, new TrackFx()).Length == tone.Length),
            ("speed 50% doubles length", Near(Frames(new TrackFx { Speed = 50 }), Rate * 2)),
            ("speed 200% halves length", Near(Frames(new TrackFx { Speed = 200 }), Rate / 2)),
            ("pitch keeps length", Near(Frames(new TrackFx { Pitch = 7 }), Rate)),
            ("trim 25-75% halves length", Near(Frames(new TrackFx { Start = 25, End = 75 }), Rate / 2)),
            ("reverb adds a tail", Frames(new TrackFx { ReverbMix = 50 }) > Rate + Rate / 4),
            ("reverse flips audio", Render(tone, new TrackFx { Reverse = true })[0] == tone[^2]),
            ("pan hard left silences right", Render(tone, new TrackFx { Pan = -100 }).Where((_, i) => (i & 1) == 1).All(s => s == 0)),
            ("bad settings clamp", Render(tone, new TrackFx { Start = 500, End = -3, Speed = 0, EchoTime = 0 }).Length > 0),
            ("every preset renders finite audio", Presets.All(p =>
            {
                var fx = new TrackFx(); p.Apply(fx);
                return Render(tone, fx).All(float.IsFinite);
            })),
            ("every mic preset is audible, finite and within full scale", VoicePreset.LiveCheck()),
            ("crop finer than 1 % (10.0-10.5 %)", Near(Frames(new TrackFx { Start = 10, End = 10.5 }), Rate / 200)),
            ("unedited clips share memory", ReferenceEquals(Render(tone, new TrackFx()), tone)),
            ("decodes a 2-minute song", DecodesLongSong()),
            ("Equalizer APO config is written correctly", EqualizerApo.SelfTest()),
        };
        foreach (var (name, ok) in checks) Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        return checks.All(c => c.Ok) ? 0 : 1;
    }

    private static bool DecodesLongSong()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "roundaudio-selftest-song.wav");
        try
        {
            using (var writer = new WaveFileWriter(path, new WaveFormat(44100, 16, 1)))
            {
                var second = new short[44100];
                for (int i = 0; i < second.Length; i++) second[i] = (short)(8000 * Math.Sin(2 * Math.PI * 330 * i / 44100.0));
                for (int s = 0; s < 120; s++) writer.WriteSamples(second, 0, second.Length);
            }
            var clip = ClipBank.Decode(path); // 44.1 kHz mono → 48 kHz stereo
            return Math.Abs(clip.Length / 2 - Rate * 120) < Rate / 10;
        }
        finally { System.IO.File.Delete(path); }
    }
}
