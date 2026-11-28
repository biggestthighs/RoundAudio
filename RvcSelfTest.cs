using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.Diagnostics;

namespace RoundAudio;

/// <summary>RoundAudio.exe --ai-test voice in.wav out.wav transpose chunkMs [cpu] — exit code 0 when every check passes.</summary>
internal static class RvcSelfTest
{
    public static int Run(string[] args)
    {
        string voiceName = args[1], input = args[2], output = args[3];
        float transpose = float.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture);
        int chunkMs = int.Parse(args[5]);
        string devices = args.Length > 6 ? args[6] : RvcModels.DefaultDevices;
        var checks = new List<(string, bool)>();

        var load = Stopwatch.StartNew();
        using var models = new RvcModels(voiceName, devices);
        Console.WriteLine("devices (content, pitch, voice): " + devices);
        Console.WriteLine($"loaded {voiceName}: {(models.Gpu ? "GPU (CUDA)" : "CPU")}, voice {models.VoiceRate} Hz, {load.ElapsedMilliseconds} ms");

        foreach (int hz in new[] { 110, 220, 440 })
        {
            var tone = new float[RvcModels.Rate16];
            for (int i = 0; i < tone.Length; i++)
                tone[i] = 0.3f * MathF.Sin(2 * MathF.PI * hz * i / RvcModels.Rate16) + 0.1f * MathF.Sin(4 * MathF.PI * hz * i / RvcModels.Rate16);
            double found = Median(models.Pitch(tone)[10..90]);
            checks.Add(($"RMVPE hears {hz} Hz as {found:0.0} Hz", Math.Abs(found / hz - 1) < 0.02));
        }

        using var reader = new AudioFileReader(input);
        ISampleProvider source = reader.WaveFormat.Channels == 2 ? new StereoToMonoSampleProvider(reader) : reader;
        if (source.WaveFormat.SampleRate != CaptureBuffer.Rate) source = new WdlResamplingSampleProvider(source, CaptureBuffer.Rate);
        var speech = new List<float>();
        var block = new float[4800];
        int read;
        while ((read = source.Read(block, 0, block.Length)) > 0) speech.AddRange(block.AsSpan(0, read));
        var mic = speech.ToArray();

        var stream = new RvcVoice(models, chunkMs, transpose, startWorker: false);
        int chunk = CaptureBuffer.Rate / 1000 * chunkMs;
        var converted = new float[mic.Length / chunk * chunk];
        var times = new List<double>();
        var stages = new List<(double, double, double)>();
        for (int at = 0; at + chunk <= mic.Length; at += chunk)
        {
            var timer = Stopwatch.StartNew();
            stream.Step(mic.AsSpan(at, chunk)).CopyTo(converted, at);
            times.Add(timer.Elapsed.TotalMilliseconds);
            stages.Add(models.LastTimings);
        }
        var late = stages.Skip(2).ToArray();
        Console.WriteLine($"stages (avg ms): content {late.Average(s => s.Item1):0}, pitch {late.Average(s => s.Item2):0}, voice {late.Average(s => s.Item3):0}");
        using (var writer = new WaveFileWriter(output, WaveFormat.CreateIeeeFloatWaveFormat(CaptureBuffer.Rate, 1)))
            writer.WriteSamples(converted, 0, converted.Length);

        var steady = times.Skip(2).ToArray();
        double average = steady.Average(), worst = steady.Max();
        checks.Add(($"real time: {average:0} ms average, {worst:0} ms worst per {chunkMs} ms chunk", average < chunkMs * 0.6));
        double rms = Math.Sqrt(converted.Average(s => (double)s * s));
        checks.Add(($"output is finite and audible (rms {rms:0.000})", converted.All(float.IsFinite) && rms > 0.01));

        double before = Median(models.Pitch(To16k(mic)).Where(f => f > 0).ToArray());
        double after = Median(models.Pitch(To16k(converted)).Where(f => f > 0).ToArray());
        double expected = before * Math.Pow(2, transpose / 12);
        checks.Add(($"pitch follows transpose: {before:0} Hz in, {after:0} Hz out, {expected:0} Hz expected", Math.Abs(after / expected - 1) < 0.08));

        foreach (var (name, ok) in checks) Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
        return checks.All(c => c.Item2) ? 0 : 1;
    }

    private static double Median(float[] values)
    {
        if (values.Length == 0) return 0;
        var sorted = values.Order().ToArray();
        return sorted[sorted.Length / 2];
    }

    private static float[] To16k(float[] x48)
    {
        var a = BiQuadFilter.LowPassFilter(CaptureBuffer.Rate, 7000, 0.5412f);
        var b = BiQuadFilter.LowPassFilter(CaptureBuffer.Rate, 7000, 1.3066f);
        var y = new float[x48.Length / 3];
        for (int i = 0; i < y.Length * 3; i++)
        {
            float s = b.Transform(a.Transform(x48[i]));
            if (i % 3 == 0) y[i / 3] = s;
        }
        return y;
    }
}
