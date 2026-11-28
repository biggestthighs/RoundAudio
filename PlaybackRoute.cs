using NAudio.CoreAudioApi;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace RoundAudio;

// A separate process owns the temporary Windows defaults and restores them on UI exit.
internal sealed class PlaybackRoute : IDisposable
{
    private readonly EventWaitHandle stop;
    private readonly Process guard;
    private PlaybackRoute(EventWaitHandle stop, Process guard) { this.stop = stop; this.guard = guard; }

    public static PlaybackRoute Start(string bus, string headset)
    {
        string token = Guid.NewGuid().ToString("N");
        using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, "RoundAudio.Ready." + token);
        var stop = new EventWaitHandle(false, EventResetMode.ManualReset, "RoundAudio.Stop." + token);
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[]{ "--audio-route", Environment.ProcessId.ToString(), token, bus, headset })
            info.ArgumentList.Add(arg);
        Process? guard = null;
        try
        {
            guard = Process.Start(info) ?? throw new IOException("Could not start playback routing.");
            for (int i = 0; i < 160 && !guard.HasExited; i++)
                if (ready.WaitOne(50)) return new PlaybackRoute(stop, guard);
            throw new InvalidOperationException("Windows could not switch the default playback route. Check that the selected headset is the Windows default and close other instances of Round Audio.");
        }
        catch { stop.Set(); guard?.Dispose(); stop.Dispose(); throw; }
    }

    public void Dispose()
    {
        stop.Set();
        guard.WaitForExit(2500);
        guard.Dispose();
        stop.Dispose();
    }

    private sealed record Saved(string Bus, Dictionary<Role,string> Originals);
    private static string Journal => Path.Combine(MixerSettings.DataDirectory, "playback-route.json");
    private const string MutexName = "Local\\RoundAudio.PlaybackOwner";
    private static bool Enter(Mutex mutex)
    {
        try { return mutex.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    public static void Recover()
    {
        using var mutex = new Mutex(false, MutexName);
        if (!Enter(mutex)) return;
        try { Restore(); } finally { mutex.ReleaseMutex(); }
    }

    public static int Guard(string[] args)
    {
        using var mutex = new Mutex(false, MutexName);
        if (!Enter(mutex)) return 2;
        try
        {
            Restore();
            using var owner = Process.GetProcessById(int.Parse(args[1]));
            using var ready = EventWaitHandle.OpenExisting("RoundAudio.Ready." + args[2]);
            using var stop = EventWaitHandle.OpenExisting("RoundAudio.Stop." + args[2]);
            string bus = args[3], headset = args[4];
            using var devices = new MMDeviceEnumerator();
            var previous = new Dictionary<Role,string>();
            foreach (var role in new[]{ Role.Console, Role.Multimedia, Role.Communications })
            {
                using var current = devices.GetDefaultAudioEndpoint(DataFlow.Render, role);
                if (current.ID == headset) previous[role] = current.ID;
            }
            if (!previous.ContainsKey(Role.Multimedia)) return 3;
            Directory.CreateDirectory(MixerSettings.DataDirectory);
            File.WriteAllText(Journal + ".tmp", JsonSerializer.Serialize(new Saved(bus, previous)));
            File.Move(Journal + ".tmp", Journal, true);
            foreach (var role in previous.Keys) SetDefault(bus, role);
            foreach (var role in previous.Keys)
            {
                using var now = devices.GetDefaultAudioEndpoint(DataFlow.Render, role);
                if (now.ID != bus) return 4;
            }
            ready.Set();
            while (!owner.HasExited && !stop.WaitOne(150)) { }
            return 0;
        }
        finally { try { Restore(); } finally { mutex.ReleaseMutex(); } }
    }

    private static void Restore()
    {
        if (!File.Exists(Journal)) return;
        var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(Journal));
        if (saved is null) return;
        using var devices = new MMDeviceEnumerator();
        foreach (var pair in saved.Originals)
        {
            using var current = devices.GetDefaultAudioEndpoint(DataFlow.Render, pair.Key);
            if (current.ID == saved.Bus) SetDefault(pair.Value, pair.Key);
        }
        File.Delete(Journal);
    }

    private static void SetDefault(string id, Role role)
    {
        var obj = (IPolicyConfig)new PolicyConfigClient();
        try { Marshal.ThrowExceptionForHR(obj.SetDefaultEndpoint(id, role)); }
        finally { Marshal.FinalReleaseComObject(obj); }
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] private class PolicyConfigClient { }
    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        void GetMixFormat(); void GetDeviceFormat(); void ResetDeviceFormat(); void SetDeviceFormat();
        void GetProcessingPeriod(); void SetProcessingPeriod(); void GetShareMode(); void SetShareMode();
        void GetPropertyValue(); void SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, Role role);
    }
}
