using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;
using NAudio.Wave;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RoundAudio;

/// <summary>
/// Always-on recording of the last N seconds of desktop audio or one app's audio, like OBS's replay buffer.
/// Create it on a background (MTA) thread: Windows audio clients from process loopback are used from that apartment.
/// </summary>
internal sealed class ReplayBuffer : IDisposable
{
    public WaveFormat Format { get; }
    public string SourceName { get; }
    public int Seconds { get; }
    public volatile string? Fault;

    private readonly AudioClient client;
    private readonly AudioCaptureClient capture;
    private readonly MMDevice? device;
    private readonly byte[] ring;
    private int start, count;
    private readonly Thread thread;
    private volatile bool stopping;

    private ReplayBuffer(AudioClient client, WaveFormat format, int seconds, string name, MMDevice? device)
    {
        this.client = client;
        this.device = device;
        Format = format;
        Seconds = seconds;
        SourceName = name;
        // 10 min of 48 kHz stereo float is 230 MB; cap at 1 GB for exotic many-channel mix formats.
        long size = Math.Min((long)format.AverageBytesPerSecond * seconds, 1L << 30);
        ring = new byte[size - size % format.BlockAlign];
        capture = client.AudioCaptureClient;
        // The capture thread is MTA like the creator; the process-loopback client is not callable from the UI's STA.
        thread = new Thread(Loop) { IsBackground = true, Name = "Replay buffer" };
        thread.Start();
    }

    /// <summary>Everything the default playback device plays (your headset), in its own mix format.</summary>
    public static ReplayBuffer ForDesktop(int seconds)
    {
        using var devices = new MMDeviceEnumerator();
        var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        try
        {
            var client = device.AudioClient;
            var format = client.MixFormat;
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 2_000_000, 0, format, Guid.Empty);
            return new ReplayBuffer(client, format, seconds, "Desktop audio", device);
        }
        catch
        {
            device.Dispose();
            throw;
        }
    }

    /// <summary>Only one app's audio (and its child processes), via Windows 10 2004+ process loopback.</summary>
    public static ReplayBuffer ForProcess(int processId, string name, int seconds)
    {
        var client = ProcessLoopback.Activate(processId);
        var format = WaveFormat.CreateIeeeFloatWaveFormat(CaptureBuffer.Rate, 2);
        const AudioClientStreamFlags AutoConvert = (AudioClientStreamFlags)0x88000000; // AUTOCONVERTPCM | SRC_DEFAULT_QUALITY
        client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback | AutoConvert, 2_000_000, 0, format, Guid.Empty);
        return new ReplayBuffer(client, format, seconds, name, null);
    }

    public double BufferedSeconds
    {
        get { lock (ring) return count / (double)Format.AverageBytesPerSecond; }
    }

    private void Loop()
    {
        var clock = Stopwatch.StartNew();
        long frames = 0;
        var scratch = new byte[Format.AverageBytesPerSecond / 2];
        try
        {
            client.Start();
            while (!stopping)
            {
                Thread.Sleep(10);
                while (capture.GetNextPacketSize() > 0)
                {
                    IntPtr data = capture.GetBuffer(out int read, out var flags);
                    int bytes = read * Format.BlockAlign;
                    if (scratch.Length < bytes) scratch = new byte[bytes];
                    if ((flags & AudioClientBufferFlags.Silent) != 0) Array.Clear(scratch, 0, bytes);
                    else Marshal.Copy(data, scratch, 0, bytes);
                    capture.ReleaseBuffer(read);
                    Write(scratch, bytes);
                    frames += read;
                }
                // Loopback delivers nothing while the source is silent: keep the clip's timing with real silence.
                long behind = (long)(clock.Elapsed.TotalSeconds * Format.SampleRate) - frames;
                if (behind > Format.SampleRate / 10)
                {
                    long gap = behind - Format.SampleRate / 20;
                    frames += gap;
                    WriteSilence(gap * Format.BlockAlign);
                }
            }
        }
        catch (COMException ex)
        {
            Fault = "Replay buffer stopped: " + SourceName + " is no longer available (" + ex.Message.Trim() + ")";
        }
        finally
        {
            try { client.Stop(); } catch (COMException) { /* device already gone */ }
            client.Dispose();
            device?.Dispose();
        }
    }

    private void Write(byte[] data, int bytes)
    {
        lock (ring)
        {
            int offset = 0;
            if (bytes > ring.Length) { offset = bytes - ring.Length; bytes = ring.Length; }
            int end = (start + count) % ring.Length;
            int first = Math.Min(bytes, ring.Length - end);
            Buffer.BlockCopy(data, offset, ring, end, first);
            Buffer.BlockCopy(data, offset + first, ring, 0, bytes - first);
            int overflow = Math.Max(0, count + bytes - ring.Length);
            start = (start + overflow) % ring.Length;
            count = Math.Min(ring.Length, count + bytes);
        }
    }

    private void WriteSilence(long bytes)
    {
        var zeros = new byte[Math.Min(bytes, 1 << 20)];
        while (bytes > 0)
        {
            int n = (int)Math.Min(bytes, zeros.Length);
            Write(zeros, n);
            bytes -= n;
        }
    }

    /// <summary>Writes the buffered audio, oldest first, to a WAV file.</summary>
    public void Save(string path)
    {
        byte[] copy;
        lock (ring)
        {
            copy = new byte[count];
            int first = Math.Min(count, ring.Length - start);
            Buffer.BlockCopy(ring, start, copy, 0, first);
            Buffer.BlockCopy(ring, 0, copy, first, count - first);
        }
        using var writer = new WaveFileWriter(path, FileFormat(Format));
        writer.Write(copy, 0, copy.Length);
    }

    // Desktop mix formats are WAVE_FORMAT_EXTENSIBLE, which NAudio's AudioFileReader cannot open.
    // The samples are identical in plain float / PCM, so save with the simple header.
    private static WaveFormat FileFormat(WaveFormat format)
    {
        if (format is not WaveFormatExtensible extensible) return format;
        bool isFloat = extensible.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71");
        return isFloat
            ? WaveFormat.CreateIeeeFloatWaveFormat(format.SampleRate, format.Channels)
            : new WaveFormat(format.SampleRate, format.BitsPerSample, format.Channels);
    }

    public void Dispose()
    {
        stopping = true;
        thread.Join(1000);
    }

    /// <summary>Apps that currently have an audio session on the default playback device.</summary>
    public static (int Pid, string Name)[] AudioApps()
    {
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        var sessions = device.AudioSessionManager.Sessions;
        var apps = new List<(int, string)>();
        for (int i = 0; i < sessions.Count; i++)
        {
            using var session = sessions[i];
            int pid = (int)session.GetProcessID;
            if (session.IsSystemSoundsSession || pid == 0 || pid == Environment.ProcessId) continue;
            try
            {
                using var process = Process.GetProcessById(pid);
                apps.Add((pid, process.ProcessName));
            }
            catch (ArgumentException) { /* exited */ }
        }
        return apps.DistinctBy(a => a.Item2.ToLowerInvariant()).OrderBy(a => a.Item2, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>RoundAudio.exe --replay-test pid seconds out.wav — records one process and prints its level.</summary>
    public static int SelfTest(string[] args)
    {
        int seconds = int.Parse(args[2]);
        var replay = Task.Run(() => args[1] == "desktop"
            ? ForDesktop(seconds + 5)
            : ForProcess(int.Parse(args[1]), "test", seconds + 5)).GetAwaiter().GetResult();
        Console.WriteLine($"format: {replay.Format}");
        Thread.Sleep(seconds * 1000);
        replay.Save(args[3]);
        double buffered = replay.BufferedSeconds;
        replay.Dispose();
        var samples = ClipBank.Decode(args[3]); // the same path a clip takes onto a pad
        double rms = Math.Sqrt(samples.Average(s => (double)s * s));
        bool timing = Math.Abs(buffered - seconds) < 0.5, heard = rms > 0.001;
        Console.WriteLine((timing ? "PASS" : "FAIL") + $" buffered {buffered:0.00} s of {seconds} s wall clock");
        Console.WriteLine((heard ? "PASS" : "FAIL") + $" captured the app's audio (rms {rms:0.0000})");
        return timing && heard ? 0 : 1;
    }

    private static class ProcessLoopback
    {
        [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAgileObject { }

        private sealed class Handler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public readonly TaskCompletionSource<IAudioClient> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
            {
                try
                {
                    operation.GetActivateResult(out int hr, out object client);
                    if (hr < 0) Done.TrySetException(Marshal.GetExceptionForHR(hr)!);
                    else Done.TrySetResult((IAudioClient)client);
                }
                catch (Exception ex) { Done.TrySetException(ex); }
            }
        }

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
        private static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid, IntPtr parameters,
            IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation operation);

        public static AudioClient Activate(int processId)
        {
            // PROPVARIANT(VT_BLOB) → AUDIOCLIENT_ACTIVATION_PARAMS { PROCESS_LOOPBACK, { pid, INCLUDE_TARGET_PROCESS_TREE } }
            IntPtr parameters = Marshal.AllocHGlobal(12), variant = Marshal.AllocHGlobal(24);
            try
            {
                Marshal.WriteInt32(parameters, 0, 1);
                Marshal.WriteInt32(parameters, 4, processId);
                Marshal.WriteInt32(parameters, 8, 0);
                for (int i = 0; i < 24; i += 8) Marshal.WriteInt64(variant, i, 0);
                Marshal.WriteInt16(variant, 0, 65);
                Marshal.WriteInt32(variant, 8, 12);
                Marshal.WriteIntPtr(variant, 16, parameters);
                var handler = new Handler();
                ActivateAudioInterfaceAsync("VAD\\Process_Loopback", typeof(IAudioClient).GUID, variant, handler, out var operation);
                var client = handler.Done.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                GC.KeepAlive(operation);
                return new AudioClient(client);
            }
            finally
            {
                Marshal.FreeHGlobal(parameters);
                Marshal.FreeHGlobal(variant);
            }
        }
    }
}
