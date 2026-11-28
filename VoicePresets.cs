using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace RoundAudio;

internal sealed record VoicePreset(string Name, double Gain = 0, double Pitch = 0, double Warmth = 0,
    double Clarity = 0, double Gate = 18, double Compression = 28, bool Robot = false, double Drive = 0,
    double Crush = 0, double LowCut = 20, double HighCut = 20, double Bass = 0, double EchoMix = 0,
    double EchoTime = 250, double EchoFeedback = 35, double ReverbMix = 0, double ReverbSize = 60)
{
    public static readonly VoicePreset[] Voice =
    [
        new("Clean", Gate: 0, Compression: 0),
        new("Warm", Warmth: 4),
        new("Clear", Warmth: -2, Clarity: 4),
        new("Deep", Pitch: -5),
        new("Chipmunk", Pitch: 7),
        new("Robot", Robot: true),
    ];

    public static readonly VoicePreset[] Troll =
    [
        new("COM mic", Gain: 12, Compression: 60, LowCut: 90, HighCut: 7, Bass: 9, Drive: 80, Crush: 12),
        new("Deep COM", Pitch: -5, Gain: 12, Compression: 60, HighCut: 5, Bass: 14, Drive: 85),
        new("Earrape", Gain: 18, Compression: 80, Bass: 16, Drive: 100, Crush: 35),
        new("Megaphone", Gain: 6, LowCut: 500, HighCut: 4, Drive: 60),
        new("Walkie-talkie", LowCut: 300, HighCut: 3, Drive: 30, Crush: 45),
        new("Radio", LowCut: 250, HighCut: 5, Drive: 20),
        new("Bitcrushed", Crush: 70),
        new("Cave", EchoMix: 40, EchoTime: 350, EchoFeedback: 50, ReverbMix: 35, ReverbSize: 80),
        new("Stadium", EchoMix: 20, EchoTime: 140, EchoFeedback: 20, ReverbMix: 45, ReverbSize: 90),
        new("Demon", Pitch: -10, Bass: 8, Drive: 35, ReverbMix: 25),
        new("Alien", Pitch: 5, Robot: true, EchoMix: 35, EchoTime: 80, EchoFeedback: 40, ReverbMix: 20),
        new("Underwater", Pitch: -2, HighCut: 1, Bass: 6, EchoMix: 25, EchoTime: 60, EchoFeedback: 55),
    ];

    /// <summary>Self-test: every preset through the real live mixer stays finite and inside full scale.</summary>
    public static bool LiveCheck() => Voice.Concat(Troll).All(p =>
    {
        var mic = new NAudio.Wave.SampleProviders.SignalGenerator(CaptureBuffer.Rate, 1) { Frequency = 180, Gain = 0.4 };
        var controls = new MixControls((float)p.Gain, (float)p.Warmth, (float)p.Clarity, (float)p.Pitch, (float)p.Gate,
            (float)p.Compression, 0, false, false, false, 0, 0, p.Robot, (float)p.Drive, (float)p.Crush, (float)p.LowCut,
            (float)p.HighCut, (float)p.Bass, (float)p.EchoMix, (float)p.EchoTime, (float)p.EchoFeedback,
            (float)p.ReverbMix, (float)p.ReverbSize);
        var mix = new LiveMix(mic, new ClipBank(), controls, false, null);
        var block = new float[960];
        bool heard = false;
        for (int i = 0; i < 150; i++)
        {
            mix.Read(block, 0, block.Length);
            if (!block.All(s => float.IsFinite(s) && Math.Abs(s) <= 1)) return false;
            heard |= block.Any(s => Math.Abs(s) > 0.01f);
        }
        return heard;
    });
}

public partial class MainWindow
{
    private readonly List<(Slider Slider, Func<VoicePreset, double> Preset, Action<MixerSettings, double> Store)> voiceControls = [];
    private readonly List<(Button Button, VoicePreset Preset)> presetButtons = [];

    private void SetupVoiceFx()
    {
        voiceControls.Add((gain, p => p.Gain, (s, v) => s.Gain = v));
        voiceControls.Add((pitch, p => p.Pitch, (s, v) => s.Pitch = v));
        voiceControls.Add((warmth, p => p.Warmth, (s, v) => s.Warmth = v));
        voiceControls.Add((clarity, p => p.Clarity, (s, v) => s.Clarity = v));
        voiceControls.Add((gate, p => p.Gate, (s, v) => s.Gate = v));
        voiceControls.Add((compressor, p => p.Compression, (s, v) => s.Compression = v));
        void Fx(Panel panel, string name, string unit, double min, double max, double value,
            Func<VoicePreset, double> preset, Action<MixerSettings, double> store, string? hint = null) =>
            voiceControls.Add((AddSlider(panel, name, unit, min, max, value, hint), preset, store));

        Fx(FxDirt, "Bass boost", " dB", 0, 18, settings.MicBass, p => p.Bass, (s, v) => s.MicBass = v);
        Fx(FxDirt, "Distortion", "%", 0, 100, settings.MicDrive, p => p.Drive, (s, v) => s.MicDrive = v,
            "Saturation, up to a fully blown-out mic.");
        Fx(FxDirt, "Bitcrush", "%", 0, 100, settings.MicCrush, p => p.Crush, (s, v) => s.MicCrush = v,
            "Lo-fi bit and sample-rate reduction.");
        Fx(FxDirt, "Low cut", " Hz", 20, 1000, settings.MicLowCut, p => p.LowCut, (s, v) => s.MicLowCut = v,
            "Removes bass below this frequency. 20 Hz = off.");
        Fx(FxDirt, "High cut", " kHz", 1, 20, settings.MicHighCut, p => p.HighCut, (s, v) => s.MicHighCut = v,
            "Removes treble above this frequency. 20 kHz = off.");
        Fx(FxSpace, "Echo mix", "%", 0, 100, settings.MicEchoMix, p => p.EchoMix, (s, v) => s.MicEchoMix = v);
        Fx(FxSpace, "Echo time", " ms", 40, 1000, settings.MicEchoTime, p => p.EchoTime, (s, v) => s.MicEchoTime = v);
        Fx(FxSpace, "Echo feedback", "%", 0, 90, settings.MicEchoFeedback, p => p.EchoFeedback, (s, v) => s.MicEchoFeedback = v);
        Fx(FxSpace, "Reverb mix", "%", 0, 100, settings.MicReverbMix, p => p.ReverbMix, (s, v) => s.MicReverbMix = v);
        Fx(FxSpace, "Reverb size", "%", 0, 100, settings.MicReverbSize, p => p.ReverbSize, (s, v) => s.MicReverbSize = v);

        foreach (var (panel, presets) in new[] { (VoicePresetPanel, VoicePreset.Voice), (TrollPresetPanel, VoicePreset.Troll) })
            foreach (var preset in presets)
            {
                var button = new Button { Content = preset.Name, MinWidth = 69, Margin = new Thickness(0, 0, 6, 6) };
                button.Click += (_, e) => ApplyVoicePreset(preset, e);
                panel.Children.Add(button);
                presetButtons.Add((button, preset));
            }
    }

    private void ApplyVoicePreset(VoicePreset preset, RoutedEventArgs e)
    {
        applyingPreset = true;
        foreach (var (slider, value, _) in voiceControls) slider.Value = value(preset);
        settings.Robot = preset.Robot;
        applyingPreset = false;
        UpdateControls(this, e);
    }

    private void UpdatePresetSelection()
    {
        var idle = (Brush)new BrushConverter().ConvertFromString("#EBE7DE")!;
        foreach (var (button, preset) in presetButtons)
        {
            bool selected = settings.Robot == preset.Robot && voiceControls.All(c => c.Slider.Value == c.Preset(preset));
            button.Background = selected ? Brushes.Black : idle;
            button.Foreground = selected ? Brushes.White : Brushes.Black;
        }
    }
}
