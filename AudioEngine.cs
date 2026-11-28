using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Runtime.InteropServices;

namespace RoundAudio;

internal sealed record AudioDevice(string Id, string Name, bool Virtual)
{
    public static AudioDevice[] List(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        var result = new List<AudioDevice>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
            {
                var name = device.FriendlyName;
                bool virtualDevice = name.Contains("Voicemeeter", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Virtual", StringComparison.OrdinalIgnoreCase);
                result.Add(new AudioDevice(device.ID, name, virtualDevice));
            }
        }
        return result.OrderBy(device => device.Name).ToArray();
    }

    public bool IsCable(string end) =>
        Name.StartsWith("CABLE " + end, StringComparison.OrdinalIgnoreCase)
        && Name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);
}

internal sealed class AudioEngine : IDisposable
{
    private readonly CaptureBuffer input = new();
    private MMDevice? micDevice, voiceDevice, headsetDevice;
    private WasapiCapture? mic;
    private WasapiOut? voice, headset;
    private LiveMix? mix;
    private volatile bool disposed;
    private volatile string? fault;
    private volatile string? monitorFault;
    public string? Fault => fault;
    public string? MonitorFault => monitorFault;
    public float Peak => mix?.Peak ?? 0;
    public long CapturedFrames => Interlocked.Read(ref capturedFrames);
    private long capturedFrames;

    public void Start(AudioDevice microphone, AudioDevice? headphones, AudioDevice? cable, ClipBank pads, MixControls controls)
    {
        using var enumerator = new MMDeviceEnumerator();
        micDevice = enumerator.GetDevice(microphone.Id);
        // WASAPI shared-mode conversion exposes a uniform mono float stream to the DSP.
        mic = new WasapiCapture(micDevice, true, 30) { WaveFormat = input.WaveFormat };
        mic.DataAvailable += (_, args) =>
        {
            var samples = MemoryMarshal.Cast<byte, float>(args.Buffer.AsSpan(0, args.BytesRecorded));
            input.Write(samples);
            Interlocked.Add(ref capturedFrames, samples.Length);
        };
        mic.RecordingStopped += (_, args) => HandleStop("Microphone", args, false);

        if (headphones is not null)
            headsetDevice = enumerator.GetDevice(headphones.Id);
        if (cable is not null)
            voiceDevice = enumerator.GetDevice(cable.Id);

        BufferedWaveProvider? monitor = null;
        if (voiceDevice is not null && headsetDevice is not null)
        {
            var monitorBuffer = new BufferedWaveProvider(WaveFormat.CreateIeeeFloatWaveFormat(CaptureBuffer.Rate, 2))
            {
                BufferDuration = TimeSpan.FromMilliseconds(250),
                DiscardOnBufferOverflow = true
            };
            try
            {
                headset = OpenOutput(headsetDevice, monitorBuffer, "Headset monitor", true);
                monitor = monitorBuffer;
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException)
            {
                monitorFault = "Headset monitor could not start.";
            }
        }

        mix = new LiveMix(input, pads, controls, voiceDevice is null, monitor);
        if (voiceDevice is not null)
            voice = OpenOutput(voiceDevice, mix.ToWaveProvider(), "Virtual microphone", false);
        else if (headsetDevice is not null)
            headset = OpenOutput(headsetDevice, mix.ToWaveProvider(), "Headset", false);
        else
            throw new InvalidOperationException("Choose a headset or connect VB-CABLE.");

        try
        {
            mic.StartRecording();
        }
        catch (COMException ex) when (DeviceInUse(ex))
        {
            throw Busy(microphone.Name, ex);
        }
        voice?.Play();
        headset?.Play();
    }

    private WasapiOut OpenOutput(MMDevice device, IWaveProvider provider, string label, bool monitorOnly)
    {
        var output = new WasapiOut(device, AudioClientShareMode.Shared, true, 35);
        output.PlaybackStopped += (_, args) => HandleStop(label, args, monitorOnly);
        try
        {
            output.Init(provider);
            return output;
        }
        catch (COMException ex) when (DeviceInUse(ex))
        {
            output.Dispose();
            throw Busy(device.FriendlyName, ex);
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private static bool DeviceInUse(COMException ex) => ex.HResult == unchecked((int)0x8889000A);

    private static InvalidOperationException Busy(string device, COMException cause) => new(
        $"{device} is in exclusive use. If Voicemeeter is running, exit it from the tray and retry.",
        cause);

    private void HandleStop(string label, StoppedEventArgs args, bool monitorOnly)
    {
        if (disposed)
            return;
        string message = args.Exception is null
            ? label + " stopped."
            : label + " stopped. Check that the device is still connected.";
        if (monitorOnly)
            monitorFault = message;
        else
            fault = message;
    }

    public void Update(MixControls controls) => mix?.SetControls(controls);
    public void SetAiVoice(RvcVoice? voice) => mix?.SetAiVoice(voice);

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        headset?.Dispose();
        voice?.Dispose();
        mic?.Dispose();
        headsetDevice?.Dispose();
        voiceDevice?.Dispose();
        micDevice?.Dispose();
    }
}
