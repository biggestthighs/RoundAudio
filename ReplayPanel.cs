using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace RoundAudio;

public partial class MainWindow
{
    private const int ClipHotkey = HotkeyBase + 20; // Ctrl+Shift+F12
    private ReplayBuffer? replay;
    private bool replayReady, replayBusy, clipping;
    private readonly DispatcherTimer replayRestart = new() { Interval = TimeSpan.FromMilliseconds(600) };

    private static string ClipsFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Round Audio Clips");

    private sealed record ReplaySourceItem(string Name, int Pid)
    {
        public override string ToString() => Pid == 0 ? "All desktop audio" : Name;
    }

    private void SetupReplay()
    {
        AddSlider(ReplayLengthPanel, "Buffer length", " s", 10, ClipBank.MaxSeconds, settings.ReplaySeconds,
            "How much audio is kept. Clipping saves all of it; crop it afterwards. 10 minutes uses about 230 MB of memory.",
            v =>
            {
                settings.ReplaySeconds = v;
                QueueSave();
                replayRestart.Stop();
                replayRestart.Start();
            });
        replayRestart.Tick += async (_, _) =>
        {
            replayRestart.Stop();
            if (replay is not null) await StartReplay();
        };
        ReplayToggle.IsChecked = settings.ReplayEnabled;
        RefreshReplaySources();
        replayReady = true;
        ShowReplayState();
        if (settings.ReplayEnabled) Loaded += async (_, _) => await StartReplay();
    }

    private void RefreshReplaySources()
    {
        var items = new List<ReplaySourceItem> { new("Desktop audio", 0) };
        try { items.AddRange(ReplayBuffer.AudioApps().Select(a => new ReplaySourceItem(a.Name, a.Pid))); }
        catch (System.Runtime.InteropServices.COMException) { /* no playback device: desktop entry only */ }
        bool was = replayReady;
        replayReady = false;
        ReplaySources.ItemsSource = items;
        ReplaySources.SelectedItem = items.FirstOrDefault(i => i.Pid != 0 && string.Equals(i.Name, settings.ReplaySource, StringComparison.OrdinalIgnoreCase))
            ?? items[0];
        replayReady = was;
    }

    private async void RefreshReplayApps(object sender, RoutedEventArgs e)
    {
        RefreshReplaySources();
        if (replay is not null && ReplaySources.SelectedItem is ReplaySourceItem item && item.Name != replay.SourceName) await StartReplay();
    }

    private async void ReplayToggleChanged(object sender, RoutedEventArgs e)
    {
        if (!replayReady) return;
        settings.ReplayEnabled = ReplayToggle.IsChecked == true;
        QueueSave();
        await StartReplay();
    }

    private async void ReplaySourceChanged(object sender, RoutedEventArgs e)
    {
        if (!replayReady || ReplaySources.SelectedItem is not ReplaySourceItem item) return;
        settings.ReplaySource = item.Pid == 0 ? null : item.Name;
        QueueSave();
        if (settings.ReplayEnabled) await StartReplay();
    }

    private async Task StartReplay()
    {
        if (replayBusy) return;
        replayBusy = true;
        try
        {
            replay?.Dispose();
            replay = null;
            if (!settings.ReplayEnabled || ReplaySources.SelectedItem is not ReplaySourceItem source) return;
            int seconds = (int)settings.ReplaySeconds;
            // Windows audio clients for app capture live in the MTA, so create them on a pool thread.
            replay = await Task.Run(() => source.Pid == 0
                ? ReplayBuffer.ForDesktop(seconds)
                : ReplayBuffer.ForProcess(source.Pid, source.Name, seconds));
            if (closed) StopReplay();
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TimeoutException
            or InvalidOperationException or ArgumentException or OutOfMemoryException)
        {
            ReplayStatus.Text = "Could not record this source. " + ex.Message;
        }
        finally
        {
            replayBusy = false;
            ShowReplayState();
        }
    }

    /// <summary>Called from the UI refresh timer.</summary>
    private void ShowReplayState()
    {
        if (replay is { Fault: { } fault })
        {
            replay.Dispose();
            replay = null;
            ReplayStatus.Text = fault + " Press ↻ and pick it again.";
        }
        static string Time(double s) => $"{(int)s / 60}:{(int)s % 60:00}";
        if (replay is { } r)
        {
            ReplayBadge.Text = "● REC";
            ReplayStatus.Text = $"Recording {(r.SourceName == "Desktop audio" ? "all desktop audio" : r.SourceName)} · {Time(r.BufferedSeconds)} of {Time(r.Seconds)} kept · Ctrl+Shift+F12 clips it from anywhere";
            ClipButton.IsEnabled = !clipping;
            return;
        }
        ReplayBadge.Text = replayBusy ? "STARTING" : "OFF";
        ClipButton.IsEnabled = false;
        if (!settings.ReplayEnabled && !ReplayStatus.Text.StartsWith("Could not", StringComparison.Ordinal))
            ReplayStatus.Text = "Turn on to keep recording the last minutes of audio, like OBS's replay buffer.";
    }

    private async void ClipClicked(object sender, RoutedEventArgs e) => await ClipReplay();

    private async Task ClipReplay()
    {
        if (replay is not { } r || clipping) return;
        clipping = true;
        try
        {
            Directory.CreateDirectory(ClipsFolder);
            string name = string.Concat(r.SourceName.Split(Path.GetInvalidFileNameChars()));
            string file = Path.Combine(ClipsFolder, $"{name} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.wav");
            await Task.Run(() => r.Save(file));
            int pad = Array.FindIndex(settings.Clips, c => c is null);
            if (pad < 0)
            {
                ReplayStatus.Text = $"Clip saved to {file}. All pads are in use: remove one, then load the clip with its … button.";
                return;
            }
            NavPads.IsChecked = true;
            await LoadClip(pad, file, restore: false);
            if (rawClips[pad] is null) return;
            EditTrack(pad);
            SetStatus($"Clipped {r.SourceName} to pad {pad + 1}. Drag the white edges on the waveform to crop it.", engine is not null);
        }
        catch (IOException ex) { ReplayStatus.Text = "Could not save the clip. " + ex.Message; }
        finally { clipping = false; }
    }

    private void OpenClipsFolder(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ClipsFolder);
        Open(ClipsFolder);
    }

    private void StopReplay()
    {
        replayRestart.Stop();
        replay?.Dispose();
        replay = null;
    }
}
