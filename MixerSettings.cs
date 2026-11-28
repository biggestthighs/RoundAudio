using System.IO;
using System.Text.Json;

namespace RoundAudio;

internal sealed class MixerSettings
{
    public const int PadCount = 6;
    public static string DataDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RoundAudio");
    private static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public string? MicId { get; set; }
    public string? HeadsetId { get; set; }
    public bool SendToChat { get; set; } = true;
    public bool MonitorMic { get; set; }
    public bool MonitorPads { get; set; } = true;
    public bool Hotkeys { get; set; } = true;
    public bool MuteMic { get; set; }
    public bool Robot { get; set; }
    public bool PcEqOnOpen { get; set; }
    public double PlaybackGain { get; set; }
    public double[] PlaybackBands { get; set; } = new double[10];
    public double Gain { get; set; }
    public double Warmth { get; set; }
    public double Clarity { get; set; }
    public double Pitch { get; set; }
    public double Gate { get; set; }
    public double Compression { get; set; }
    public bool ReplayEnabled { get; set; }
    public double ReplaySeconds { get; set; } = 60;
    public string? ReplaySource { get; set; } // process name, null = all desktop audio
    public bool AiEnabled { get; set; }
    public string? AiVoice { get; set; }
    public double AiTranspose { get; set; } = 12;
    public double AiChunkMs { get; set; } = 200;
    public double MicDrive { get; set; }
    public double MicCrush { get; set; }
    public double MicLowCut { get; set; } = 20;
    public double MicHighCut { get; set; } = 20;
    public double MicBass { get; set; }
    public double MicEchoMix { get; set; }
    public double MicEchoTime { get; set; } = 250;
    public double MicEchoFeedback { get; set; } = 35;
    public double MicReverbMix { get; set; }
    public double MicReverbSize { get; set; } = 60;
    public double PadLevel { get; set; } = -9;
    public double Bass { get; set; }
    public double Treble { get; set; }
    public string?[] Clips { get; set; } = new string?[PadCount];
    public TrackFx[] PadEffects { get; set; } = NewEffects();

    private static TrackFx[] NewEffects() => Enumerable.Range(0, PadCount).Select(_ => new TrackFx()).ToArray();

    public static MixerSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFile))
            {
                var settings = JsonSerializer.Deserialize<MixerSettings>(File.ReadAllText(SettingsFile));
                if (settings is not null)
                {
                    var clips = new string?[PadCount];
                    if (settings.Clips is not null)
                        Array.Copy(settings.Clips, clips, Math.Min(clips.Length, settings.Clips.Length));
                    settings.Clips = clips;
                    var effects = NewEffects();
                    for (int i = 0; i < Math.Min(PadCount, settings.PadEffects?.Length ?? 0); i++)
                        effects[i] = settings.PadEffects![i] ?? effects[i];
                    settings.PadEffects = effects;
                    if (settings.PlaybackBands is not { Length: 10 }) settings.PlaybackBands = new double[10];
                    return settings;
                }
            }
        }
        catch (JsonException) { }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return new MixerSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(SettingsFile + ".tmp", JsonSerializer.Serialize(this));
        File.Move(SettingsFile + ".tmp", SettingsFile, overwrite: true);
    }
}

