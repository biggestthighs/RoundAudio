using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using NAudio.Dsp;
using System.Diagnostics;
using System.IO;

namespace RoundAudio;

/// <summary>
/// The AI voice models for one voice: ContentVec (what you say), RMVPE (your pitch) and an RVC voice (who it sounds like).
/// Loading takes seconds and ~1 GB of memory, so this is created once per voice and shared by streams.
/// Mirrors RVC 2.2.231006: 16 kHz analysis, ContentVec layer 12 (v2) or layer 9 + projection (v1), RMVPE threshold 0.03.
/// </summary>
internal sealed class RvcModels : IDisposable
{
    public const int Rate16 = 16000;
    public static string Folder => Path.Combine(MixerSettings.DataDirectory, "ai");
    public static string VoicesFolder => Path.Combine(Folder, "voices");

    private const int Fft = 1024, Hop = 160, Mels = 128;
    private static readonly float[] Hann = Enumerable.Range(0, Fft).Select(k => (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * k / Fft))).ToArray();
    private static readonly (int Start, float[] Weights)[] MelBank = BuildMelBank();
    private static readonly float FftScale = MeasureFftScale();
    private static readonly double MelMin = 1127 * Math.Log(1 + 50 / 700.0), MelMax = 1127 * Math.Log(1 + 1100 / 700.0);

    private readonly InferenceSession encoder, pitch, voice;
    private readonly string featureOutput;
    private readonly int featureSize;
    private readonly Random noise = new();
    private readonly bool hasSkip;
    public const string DefaultDevices = "ggg";
    public int VoiceRate { get; }
    public bool Gpu { get; }
    public string VoiceName { get; }

    public static string[] Voices() => Directory.Exists(VoicesFolder)
        ? Directory.GetFiles(VoicesFolder, "*.onnx").Select(p => Path.GetFileNameWithoutExtension(p)!).Order().ToArray()
        : [];

    public static bool Installed => File.Exists(Path.Combine(Folder, "contentvec.onnx")) && File.Exists(Path.Combine(Folder, "rmvpe.onnx"));

    /// <param name="devices">Per model (content, pitch, voice): 'g' = NVIDIA GPU via CUDA, 'c' = CPU.</param>
    public RvcModels(string voiceName, string devices = DefaultDevices)
    {
        VoiceName = voiceName;
        try
        {
            bool gpu0, gpu1, gpu2;
            (encoder, gpu0) = Open(Path.Combine(Folder, "contentvec.onnx"), devices[0] == 'g');
            (pitch, gpu1) = Open(Path.Combine(Folder, "rmvpe.onnx"), devices[1] == 'g');
            (voice, gpu2) = Open(Path.Combine(VoicesFolder, voiceName + ".onnx"), devices[2] == 'g');
            Gpu = gpu0 || gpu1 || gpu2;
            hasSkip = voice.InputMetadata.ContainsKey("skip");
            if (!voice.InputMetadata.ContainsKey("pitchf"))
                throw new InvalidDataException("This voice model has no pitch input. Use an RVC model with f0.");
            featureSize = voice.InputMetadata["phone"].Dimensions[2];
            if (featureSize is not (256 or 768))
                throw new InvalidDataException("Unsupported voice model.");
            featureOutput = featureSize == 768 ? "feats768" : "feats256";
            // Warm up (DirectML compiles shaders on first run) and learn the voice's rate: RVC makes one frame per 10 ms.
            var warm = new float[320 * 25 + 80];
            int frames = 2 * ((warm.Length - 80) / 320);
            VoiceRate = (int)Math.Round(Convert(warm, 0).Length * 100.0 / frames / 1000) * 1000;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // NVIDIA's CUDA 13 + cuDNN 9 DLLs live in ai\cuda; Windows must find them before ORT loads its CUDA provider.
    static RvcModels()
    {
        string cuda = Path.Combine(Folder, "cuda");
        if (Directory.Exists(cuda))
            Environment.SetEnvironmentVariable("PATH", cuda + ";" + Environment.GetEnvironmentVariable("PATH"));
    }

    private static (InferenceSession, bool Gpu) Open(string path, bool gpu)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("AI model missing: " + Path.GetFileName(path), path);
        if (gpu)
        {
            try
            {
                var options = new SessionOptions();
                options.AppendExecutionProvider_CUDA(0);
                return (new InferenceSession(path, options), true);
            }
            catch (Exception ex) when (ex is OnnxRuntimeException or DllNotFoundException or EntryPointNotFoundException)
            { /* No NVIDIA GPU or CUDA files: fall back to the CPU below. */ }
        }
        return (new InferenceSession(path, new SessionOptions { IntraOpNumThreads = Math.Max(2, Environment.ProcessorCount / 2) }), false);
    }

    /// <summary>16 kHz audio of length 320n + 80 → converted audio at <see cref="VoiceRate"/>, 2n frames of 10 ms.</summary>
    /// <summary>Milliseconds spent in content, pitch and voice on the last <see cref="Convert"/>.</summary>
    public (double Content, double Pitch, double Voice) LastTimings { get; private set; }

    /// <summary>
    /// 16 kHz audio of length 320n + 80 → converted audio at <see cref="VoiceRate"/>, 2n frames of 10 ms.
    /// With <paramref name="keepFrames"/> &gt; 0 only the last frames are decoded (models exported by Round Audio).
    /// </summary>
    public float[] Convert(float[] audio16, float transpose, int keepFrames = 0)
    {
        var timer = Stopwatch.StartNew();
        var (feats, n) = Features(audio16);
        double content = timer.Elapsed.TotalMilliseconds;
        int frames = 2 * n;
        var f0 = Pitch(audio16);
        double pitchDone = timer.Elapsed.TotalMilliseconds;
        var phone = new float[frames * featureSize];
        for (int t = 0; t < frames; t++)
            Array.Copy(feats, t / 2 * featureSize, phone, t * featureSize, featureSize); // ×2 nearest, as RVC interpolates
        var pitchf = new float[frames];
        var coarse = new long[frames];
        float shift = MathF.Pow(2, transpose / 12);
        for (int t = 0; t < frames; t++)
        {
            float hz = t < f0.Length ? f0[t] * shift : 0;
            pitchf[t] = hz;
            double mel = 1127 * Math.Log(1 + hz / 700.0);
            if (mel > 0) mel = (mel - MelMin) * 254 / (MelMax - MelMin) + 1;
            coarse[t] = (long)Math.Round(Math.Clamp(mel, 1, 255));
        }
        var rnd = new float[192 * frames];
        for (int i = 0; i < rnd.Length; i += 2)
        {
            // Box-Muller normal noise, scaled like RVC's inference (0.66666).
            double u = 1 - noise.NextDouble(), v = noise.NextDouble(), r = Math.Sqrt(-2 * Math.Log(u)) * 0.66666;
            rnd[i] = (float)(r * Math.Cos(2 * Math.PI * v));
            if (i + 1 < rnd.Length) rnd[i + 1] = (float)(r * Math.Sin(2 * Math.PI * v));
        }
        var inputs = new List<NamedOnnxValue>
        {
            NamedOnnxValue.CreateFromTensor("phone", new DenseTensor<float>(phone, [1, frames, featureSize])),
            NamedOnnxValue.CreateFromTensor("phone_lengths", new DenseTensor<long>(new long[] { frames }, [1])),
            NamedOnnxValue.CreateFromTensor("pitch", new DenseTensor<long>(coarse, [1, frames])),
            NamedOnnxValue.CreateFromTensor("pitchf", new DenseTensor<float>(pitchf, [1, frames])),
            NamedOnnxValue.CreateFromTensor("ds", new DenseTensor<long>(new long[] { 0 }, [1])),
            NamedOnnxValue.CreateFromTensor("rnd", new DenseTensor<float>(rnd, [1, 192, frames])),
        };
        if (hasSkip)
        {
            long skip = keepFrames > 0 ? Math.Max(0, frames - keepFrames) : 0;
            inputs.Add(NamedOnnxValue.CreateFromTensor("skip", new DenseTensor<long>(new[] { skip }, [1])));
        }
        using var results = voice.Run(inputs);
        var audio = results.First().AsTensor<float>().ToArray();
        LastTimings = (content, pitchDone - content, timer.Elapsed.TotalMilliseconds - pitchDone);
        return audio;
    }

    private (float[] Feats, int Frames) Features(float[] audio16)
    {
        using var results = encoder.Run(
            [NamedOnnxValue.CreateFromTensor("audio", new DenseTensor<float>(audio16, [1, audio16.Length]))], [featureOutput]);
        var tensor = results.First().AsTensor<float>();
        return (tensor.ToArray(), tensor.Dimensions[1]);
    }

    /// <summary>RMVPE pitch in Hz per 10 ms frame (0 = unvoiced) for 16 kHz audio.</summary>
    public float[] Pitch(float[] audio16)
    {
        int frames = 1 + audio16.Length / Hop, padded = 32 * ((frames - 1) / 32 + 1);
        var mel = new float[Mels * padded]; // padding stays 0, like RVC's constant pad of the log-mel
        var spectrum = new Complex[Fft];
        var magnitude = new float[Fft / 2 + 1];
        int last = audio16.Length - 1;
        for (int f = 0; f < frames; f++)
        {
            int start = f * Hop - Fft / 2; // centered frames with reflect padding (torch.stft center=True)
            for (int k = 0; k < Fft; k++)
            {
                int i = start + k;
                if (i < 0) i = -i;
                if (i > last) i = 2 * last - i;
                spectrum[k].X = audio16[Math.Clamp(i, 0, last)] * Hann[k];
                spectrum[k].Y = 0;
            }
            FastFourierTransform.FFT(true, 10, spectrum);
            for (int b = 0; b < magnitude.Length; b++)
                magnitude[b] = MathF.Sqrt(spectrum[b].X * spectrum[b].X + spectrum[b].Y * spectrum[b].Y) * FftScale;
            for (int m = 0; m < Mels; m++)
            {
                var (first, weights) = MelBank[m];
                float sum = 0;
                for (int j = 0; j < weights.Length; j++) sum += weights[j] * magnitude[first + j];
                mel[m * padded + f] = MathF.Log(Math.Max(sum, 1e-5f));
            }
        }
        using var results = pitch.Run([NamedOnnxValue.CreateFromTensor("input", new DenseTensor<float>(mel, [1, Mels, padded]))]);
        var salience = results.First().AsTensor<float>().ToArray();
        var f0 = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            int row = f * 360, center = 0;
            for (int c = 1; c < 360; c++) if (salience[row + c] > salience[row + center]) center = c;
            if (salience[row + center] <= 0.03f) continue;
            double product = 0, weight = 0;
            for (int c = Math.Max(0, center - 4); c <= Math.Min(359, center + 4); c++)
            {
                product += salience[row + c] * (20.0 * c + 1997.3794084376191);
                weight += salience[row + c];
            }
            f0[f] = (float)(10 * Math.Pow(2, product / weight / 1200));
        }
        return f0;
    }

    // librosa.filters.mel(sr=16000, n_fft=1024, n_mels=128, fmin=30, fmax=8000, htk=True), Slaney-normalised.
    private static (int, float[])[] BuildMelBank()
    {
        static double ToMel(double hz) => 2595 * Math.Log10(1 + hz / 700);
        static double ToHz(double mel) => 700 * (Math.Pow(10, mel / 2595) - 1);
        double low = ToMel(30), high = ToMel(8000);
        var edges = Enumerable.Range(0, Mels + 2).Select(i => ToHz(low + (high - low) * i / (Mels + 1))).ToArray();
        var bank = new (int, float[])[Mels];
        for (int m = 0; m < Mels; m++)
        {
            double norm = 2 / (edges[m + 2] - edges[m]);
            var weights = new List<float>();
            int first = -1;
            for (int b = 0; b <= Fft / 2; b++)
            {
                double hz = b * (double)Rate16 / Fft;
                double w = Math.Max(0, Math.Min((hz - edges[m]) / (edges[m + 1] - edges[m]), (edges[m + 2] - hz) / (edges[m + 2] - edges[m + 1])));
                if (w <= 0) { if (first >= 0) break; continue; }
                if (first < 0) first = b;
                weights.Add((float)(w * norm));
            }
            bank[m] = (Math.Max(first, 0), [.. weights]);
        }
        return bank;
    }

    // NAudio's forward FFT divides by N; torch.stft does not. Measure instead of assuming.
    private static float MeasureFftScale()
    {
        var impulse = new Complex[Fft];
        impulse[0].X = 1;
        FastFourierTransform.FFT(true, 10, impulse);
        return 1 / impulse[0].X;
    }

    public void Dispose()
    {
        encoder?.Dispose();
        pitch?.Dispose();
        voice?.Dispose();
    }
}

/// <summary>
/// Real-time AI voice: the audio thread hands 48 kHz mic audio in and takes converted audio out without waiting;
/// a worker converts fixed chunks with ~1 s of context and joins them with an overlap-matched crossfade (SOLA).
/// Delay ≈ chunk + crossfade + inference time.
/// </summary>
internal sealed class RvcVoice : IDisposable
{
    private const int Rate = CaptureBuffer.Rate;
    private readonly RvcModels models;
    private readonly int chunk48, chunk16, fade48, search48, need48;
    private readonly float[] history16;
    private readonly float[] tail;
    private bool hasTail;
    private readonly Ring inbound = new(Rate * 2), outbound = new(Rate * 2);
    private readonly AutoResetEvent wake = new(false);
    private readonly Thread? worker;
    private volatile bool stopping;
    // 48 kHz → 16 kHz: 4th-order Butterworth low-pass, then keep every 3rd sample; RVC also high-passes at 48 Hz.
    private readonly BiQuadFilter lowA = BiQuadFilter.LowPassFilter(Rate, 7000, 0.5412f), lowB = BiQuadFilter.LowPassFilter(Rate, 7000, 1.3066f);
    private readonly BiQuadFilter highPass = BiQuadFilter.HighPassFilter(RvcModels.Rate16, 48, 0.707f);
    private int decimate;

    public volatile float Transpose;
    public volatile string? Fault;
    public double LastMs { get; private set; }
    public int ChunkMs { get; }
    private int underruns;
    public int Underruns => Volatile.Read(ref underruns);

    public RvcVoice(RvcModels models, int chunkMs, float transpose, bool startWorker = true)
    {
        this.models = models;
        ChunkMs = chunkMs;
        Transpose = transpose;
        chunk48 = Rate / 1000 * chunkMs;
        chunk16 = chunk48 / 3;
        fade48 = Rate / 1000 * 40;
        search48 = Rate / 1000 * 12;
        need48 = chunk48 + fade48 + search48;
        int frames = (int)Math.Ceiling((need48 / (double)Rate + 0.6) * RvcModels.Rate16 / 320);
        history16 = new float[320 * frames + 80];
        tail = new float[fade48];
        outbound.Write(new float[Rate / 1000 * 30]); // cushion against inference jitter
        if (!startWorker) return;
        Step(new float[chunk48]); // the first GPU run at this window size is slow; do it before going live
        hasTail = false;
        worker = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "AI voice" };
        worker.Start();
    }

    /// <summary>Audio thread: mono 48 kHz in, converted audio out (same length). Never blocks on the model.</summary>
    public void Process(Span<float> block)
    {
        int queued;
        lock (inbound)
        {
            inbound.Write(block);
            queued = inbound.Count;
        }
        if (queued >= chunk48) wake.Set();
        int got;
        lock (outbound) got = outbound.Read(block);
        if (got < block.Length)
        {
            block[got..].Clear();
            if (!stopping) Interlocked.Increment(ref underruns);
        }
    }

    private void Loop()
    {
        var chunk = new float[chunk48];
        while (!stopping)
        {
            wake.WaitOne(250);
            while (!stopping)
            {
                lock (inbound)
                {
                    if (inbound.Count < chunk48) break;
                    inbound.Read(chunk);
                }
                float[] converted;
                var timer = Stopwatch.StartNew();
                try { converted = Step(chunk); }
                catch (Exception ex) when (ex is OnnxRuntimeException or InvalidOperationException or OutOfMemoryException)
                {
                    Fault = "AI voice stopped: " + ex.Message;
                    return;
                }
                LastMs = timer.Elapsed.TotalMilliseconds;
                lock (outbound)
                {
                    outbound.Write(converted);
                    if (outbound.Count > chunk48 * 3) outbound.Skip(outbound.Count - chunk48 * 2); // keep delay bounded
                }
            }
        }
    }

    /// <summary>Converts one chunk (48 kHz) and returns the same amount of output. Public for the self-test.</summary>
    public float[] Step(ReadOnlySpan<float> input48)
    {
        var fresh = new float[chunk16];
        for (int i = 0, w = 0; i < input48.Length; i++)
        {
            float s = lowB.Transform(lowA.Transform(input48[i]));
            if (decimate++ % 3 == 0 && w < fresh.Length) fresh[w++] = highPass.Transform(s);
        }
        Array.Copy(history16, chunk16, history16, 0, history16.Length - chunk16);
        fresh.CopyTo(history16, history16.Length - chunk16);

        // Decode only what we keep, plus 80 ms so the decoder's start-up edge stays out of the output.
        var voice = models.Convert(history16, Transpose, (int)Math.Ceiling(need48 * 100.0 / Rate) + 8);
        // The newest need48 samples of output, resampled to 48 kHz.
        var segment = new float[need48];
        double step = models.VoiceRate / (double)Rate, start = voice.Length - need48 * step;
        for (int i = 0; i < need48; i++)
        {
            double at = Math.Max(0, start + i * step);
            int i0 = Math.Min((int)at, voice.Length - 1), i1 = Math.Min(i0 + 1, voice.Length - 1);
            segment[i] = (float)(voice[i0] + (voice[i1] - voice[i0]) * (at - i0));
        }

        int offset = search48;
        if (hasTail)
        {
            double best = double.MinValue;
            for (int k = 0; k <= search48; k++)
            {
                double dot = 0, energy = 1e-8;
                for (int i = 0; i < fade48; i++) { dot += tail[i] * segment[k + i]; energy += segment[k + i] * segment[k + i]; }
                double score = dot / Math.Sqrt(energy);
                if (score > best) { best = score; offset = k; }
            }
        }
        var output = new float[chunk48];
        for (int i = 0; i < fade48; i++)
        {
            float fadeIn = hasTail ? 0.5f - 0.5f * MathF.Cos(MathF.PI * (i + 0.5f) / fade48) : 1;
            output[i] = tail[i] * (1 - fadeIn) + segment[offset + i] * fadeIn;
        }
        Array.Copy(segment, offset + fade48, output, fade48, chunk48 - fade48);
        Array.Copy(segment, offset + chunk48, tail, 0, fade48);
        hasTail = true;
        return output;
    }

    public void Dispose()
    {
        stopping = true;
        wake.Set();
        worker?.Join(2000);
        wake.Dispose();
    }

    private sealed class Ring(int capacity)
    {
        private readonly float[] data = new float[capacity];
        private int start;
        public int Count { get; private set; }

        public void Write(ReadOnlySpan<float> input)
        {
            if (input.Length > data.Length) input = input[^data.Length..];
            if (Count + input.Length > data.Length) Skip(Count + input.Length - data.Length); // drop oldest
            int end = (start + Count) % data.Length, first = Math.Min(input.Length, data.Length - end);
            input[..first].CopyTo(data.AsSpan(end));
            input[first..].CopyTo(data);
            Count += input.Length;
        }

        public int Read(Span<float> output)
        {
            int n = Math.Min(output.Length, Count), first = Math.Min(n, data.Length - start);
            data.AsSpan(start, first).CopyTo(output);
            data.AsSpan(0, n - first).CopyTo(output[first..]);
            Skip(n);
            return n;
        }

        public void Skip(int n)
        {
            start = (start + n) % data.Length;
            Count -= n;
        }
    }
}
