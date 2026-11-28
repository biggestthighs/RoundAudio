using NAudio.CoreAudioApi;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;

namespace RoundAudio;

public partial class MainWindow
{
    private PcPlayback? pcPlayback;
    private PlaybackRoute? playbackRoute;
    private readonly Slider[] eqBands = new Slider[10];
    private Slider headsetLevel = null!, microphoneLevel = null!;
    private bool readingVolumes, selectingCurve;
    private long lastPoll;
    private static int ActualLevel(AudioDevice? selected)
    {
        if (selected == null) return -1;
        using var devices = new MMDeviceEnumerator();
        using var device = devices.GetDevice(selected.Id);
        return (int)Math.Round(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100);
    }

    private void SetupPlaybackControls()
    {
        headsetLevel = AddSlider(SystemLevelPanel, "Headset master volume", "%", 0, 100, 0,
            changed: v => WriteVolume(HeadsetDevice.SelectedItem as AudioDevice, v));
        microphoneLevel = AddSlider(MicHardwarePanel, "Windows microphone volume", "%", 0, 100, 0,
            changed: v => WriteVolume(MicDevice.SelectedItem as AudioDevice, v));
        for (int i = 0; i < eqBands.Length; i++)
        {
            int band = i, hz = HeadphoneCurve.Frequencies[i];
            eqBands[i] = AddSlider(i < 5 ? LowBands : HighBands, hz < 1000 ? $"{hz} Hz" : $"{hz/1000} kHz", " dB",
                -12, 12, settings.PlaybackBands[i], changed: v =>
                {
                    settings.PlaybackBands[band] = v;
                    if (!selectingCurve) ApplyCurve();
                });
        }
        AddSlider(TrimPanel, "Playback preamp", " dB", -24, 12, settings.PlaybackGain,
            "Trims all PC audio. With Equalizer APO, anything above 0 dB is capped so loud sounds never distort: for more loudness, raise Headset master volume.",
            v => { settings.PlaybackGain = v; ApplyCurve(); });
        foreach (var pair in HeadphoneCurve.Presets)
        {
            var button = new Button { Content = pair.Key, Margin = new Thickness(0,0,6,4) };
            button.Click += (_,_) =>
            {
                selectingCurve = true;
                for (int i = 0; i < eqBands.Length; i++) eqBands[i].Value = pair.Value[i];
                selectingCurve = false;
                ApplyCurve();
            };
            ListeningPresets.Children.Add(button);
        }
        ShowEqRoute();
        PollPlayback();
    }

    private void WriteVolume(AudioDevice? selected, double value)
    {
        if (readingVolumes || selected == null) return;
        try
        {
            using var devices = new MMDeviceEnumerator();
            using var device = devices.GetDevice(selected.Id);
            device.AudioEndpointVolume.MasterVolumeLevelScalar = (float)value / 100;
        }
        catch (COMException ex) { SetStatus("Windows volume is unavailable. " + ex.Message, false); }
    }

    private HeadphoneCurve CurrentCurve() => new(settings.PlaybackGain, (double[])settings.PlaybackBands.Clone());
    private bool ApoActive => EqualizerApo.InstalledOn((HeadsetDevice.SelectedItem as AudioDevice)?.Id);

    private void ApplyCurve()
    {
        pcPlayback?.Update(CurrentCurve());
        if (ApoActive) WriteApo();
        QueueSave();
    }

    private void WriteApo()
    {
        try
        {
            EqualizerApo.Write(CurrentCurve());
            PcRouteStatus.Text = "Equalizer APO is on this headset: these bands apply to all PC audio, with no delay.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            PcRouteStatus.Text = "Could not update Equalizer APO. " + ex.Message;
        }
    }

    /// <summary>With APO on the headset, the Voicemeeter VAIO3 route is not needed: hide it and drive APO.</summary>
    private void ShowEqRoute()
    {
        bool apo = ApoActive;
        PcMode.Visibility = apo ? Visibility.Collapsed : Visibility.Visible;
        if (!apo) return;
        if (pcPlayback is not null) StopPcMix();
        settings.PcEqOnOpen = false;
        WriteApo();
    }

    private void PollPlayback()
    {
        if (pcPlayback?.Fault is string message)
        {
            StopPcMix();
            PcRouteStatus.Text = message + " Direct playback requested.";
        }
        long now = Environment.TickCount64;
        if (now - lastPoll < 650) return;
        lastPoll = now;
        readingVolumes = true;
        try
        {
            SyncVolume(headsetLevel, HeadsetDevice.SelectedItem as AudioDevice);
            SyncVolume(microphoneLevel, MicDevice.SelectedItem as AudioDevice);
        }
        finally { readingVolumes = false; }
    }

    private static void SyncVolume(Slider slider, AudioDevice? device)
    {
        if (slider.IsMouseCaptureWithin) return;
        try
        {
            int v = ActualLevel(device);
            slider.IsEnabled = v >= 0;
            if (v >= 0) slider.Value = v;
        }
        catch (COMException) { slider.IsEnabled = false; }
    }

    private void TogglePcMix(object sender, RoutedEventArgs e)
    {
        if (pcPlayback == null) StartPcMix();
        else { settings.PcEqOnOpen = false; StopPcMix(); QueueSave(); }
    }

    private void StartPcMix()
    {
        if (pcPlayback != null) return;
        var player = new PcPlayback();
        try
        {
            var headset = HeadsetDevice.SelectedItem as AudioDevice
                ?? throw new InvalidOperationException("Select a headset in Routing.");
            var bus = AudioDevice.List(DataFlow.Render).FirstOrDefault(d =>
                d.Name.Contains("VoiceMeeter VAIO3", StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("The Voicemeeter VAIO3 playback driver is required for PC EQ on this setup.");
            foreach (var process in Process.GetProcessesByName("voicemeeter8"))
            {
                process.Dispose();
                throw new InvalidOperationException("Exit Voicemeeter Potato before using its VAIO3 playback device here.");
            }
            player.Start(bus.Id, headset.Id, CurrentCurve());
            playbackRoute = PlaybackRoute.Start(bus.Id, headset.Id);
            pcPlayback = player;
            PcMode.Content = "Use direct playback";
            PcRouteStatus.Text = "PC EQ active · Windows default playback → " + headset.Name;
            settings.PcEqOnOpen = true;
            QueueSave();
        }
        catch (Exception ex)
        {
            player.Dispose();
            PcRouteStatus.Text = ex.Message;
        }
    }

    private void StopPcMix()
    {
        try { playbackRoute?.Dispose(); }
        finally
        {
            playbackRoute = null;
            pcPlayback?.Dispose();
            pcPlayback = null;
            PcMode.Content = "Enable PC equalizer";
            PcRouteStatus.Text = "Direct headset playback · enable PC equalizer to apply the bands below.";
        }
    }

    private void OpenGhub(object sender, RoutedEventArgs e)
    {
        string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LGHUB", "lghub.exe");
        if (File.Exists(exe)) Open(exe);
        else PcRouteStatus.Text = "Logitech G HUB is unavailable on this PC.";
    }
}
