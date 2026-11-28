using Microsoft.Win32;
using System.IO;

namespace RoundAudio;

/// <summary>Drives Equalizer APO from the Headset page: Round Audio owns roundaudio.txt and includes it from config.txt.</summary>
internal static class EqualizerApo
{
    private const string Include = "Include: roundaudio.txt";

    private static string? ConfigFolder =>
        Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\EqualizerAPO", "ConfigPath", null) as string;

    /// <summary>True when APO's Device Selector installed it on this playback endpoint ("{0.0.0.00000000}.{guid}").</summary>
    public static bool InstalledOn(string? endpointId)
    {
        if (endpointId is null || ConfigFolder is null) return false;
        string guid = endpointId[(endpointId.LastIndexOf('.') + 1)..];
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\EqualizerAPO\Child APOs\" + guid);
        return key is not null;
    }

    /// <summary>Writes the curve; APO notices the file change and applies it within a moment, no restart needed.</summary>
    public static void Write(HeadphoneCurve curve, string? folder = null)
    {
        folder ??= ConfigFolder ?? throw new InvalidOperationException("Equalizer APO is not installed.");
        // APO has no limiter: pull the preamp down by the biggest boost, and never above 0 dB, so nothing clips.
        // Loudness belongs on the headset's own volume, which does not distort.
        double boost = Math.Max(0, curve.Bands.Max());
        var lines = new List<string>
        {
            "# Written by Round Audio (Headset page). Edit the EQ there; changes here are overwritten.",
            FormattableString.Invariant($"Preamp: {Math.Min(0, curve.Gain) - boost:0.0} dB"),
        };
        for (int i = 0; i < curve.Bands.Length; i++)
            if (curve.Bands[i] != 0)
                lines.Add(FormattableString.Invariant(
                    $"Filter: ON PK Fc {HeadphoneCurve.Frequencies[i]} Hz Gain {curve.Bands[i]:0.0} dB Q 1.4"));
        WriteAtomically(Path.Combine(folder, "roundaudio.txt"), string.Join("\r\n", lines) + "\r\n");

        string config = Path.Combine(folder, "config.txt");
        if (File.Exists(config) && File.ReadAllText(config).Contains(Include, StringComparison.OrdinalIgnoreCase)) return;
        string backup = config + ".before-roundaudio";
        if (File.Exists(config) && !File.Exists(backup)) File.Copy(config, backup);
        // Replaces APO's demo config, which also applied a -6 dB preamp to everything.
        WriteAtomically(config, "# Round Audio controls this EQ: Round Audio > Headset.\r\n"
            + "# Your previous config is saved as config.txt.before-roundaudio.\r\n" + Include + "\r\n");
    }

    /// <summary>Self-test in a temp folder: config.txt gets the include once, the old config is backed up, filters are right.</summary>
    public static bool SelfTest()
    {
        string folder = Path.Combine(Path.GetTempPath(), "roundaudio-apo-test");
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, "config.txt"), "Preamp: -6 dB\r\nInclude: example.txt\r\n");
            var bands = new double[10];
            bands[0] = 6; bands[7] = -3;
            Write(new HeadphoneCurve(-2, bands), folder);
            bool trimmed = File.ReadAllText(Path.Combine(folder, "roundaudio.txt")).Contains("Preamp: -8.0 dB"); // -2 trim, -6 headroom
            Write(new HeadphoneCurve(12, bands), folder); // second write must not re-backup or duplicate the include
            string eq = File.ReadAllText(Path.Combine(folder, "roundaudio.txt"));
            string config = File.ReadAllText(Path.Combine(folder, "config.txt"));
            return trimmed && eq.Contains("Preamp: -6.0 dB") && eq.Contains("Filter: ON PK Fc 31 Hz Gain 6.0 dB Q 1.4")
                && eq.Contains("Filter: ON PK Fc 4000 Hz Gain -3.0 dB Q 1.4") && !eq.Contains("Fc 63 Hz")
                && config.Split(Include).Length == 2 && !config.Contains("example.txt")
                && File.ReadAllText(Path.Combine(folder, "config.txt.before-roundaudio")).Contains("example.txt");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // APO reloads on file change; never let it read a half-written file.
    private static void WriteAtomically(string path, string text)
    {
        if (File.Exists(path) && File.ReadAllText(path) == text) return;
        File.WriteAllText(path + ".tmp", text);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
