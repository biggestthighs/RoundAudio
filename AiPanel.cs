using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace RoundAudio;

public partial class MainWindow
{
    private RvcModels? aiModels;
    private RvcVoice? aiStream;
    private bool aiReady, aiBusy;
    private readonly DispatcherTimer aiRestart = new() { Interval = TimeSpan.FromMilliseconds(450) };

    private void SetupAi()
    {
        AddSlider(AiPitchPanel, "Voice pitch", " st", -12, 24, settings.AiTranspose,
            "How far your pitch moves before the AI voice sings it. About +12 suits a lower voice; lower it if the voice cracks.",
            v =>
            {
                settings.AiTranspose = v;
                if (aiStream is not null) aiStream.Transpose = (float)v;
                QueueSave();
            });
        AddSlider(AiDelayPanel, "Chunk", " ms", 100, 400, settings.AiChunkMs,
            "Smaller chunks = less delay, larger = smoother. Total delay is roughly chunk + 0.1 s.",
            v =>
            {
                settings.AiChunkMs = v;
                QueueSave();
                aiRestart.Stop();
                aiRestart.Start();
            });
        aiRestart.Tick += async (_, _) =>
        {
            aiRestart.Stop();
            if (aiModels is not null && !aiBusy) await ReloadAi();
        };
        AiToggle.IsChecked = settings.AiEnabled;
        RefreshVoices(settings.AiVoice);
        aiReady = true;
        ShowAiState();
        if (settings.AiEnabled) Loaded += async (_, _) => await ReloadAi();
    }

    private void RefreshVoices(string? select)
    {
        var voices = RvcModels.Voices();
        bool was = aiReady;
        aiReady = false;
        AiVoices.ItemsSource = voices;
        AiVoices.SelectedItem = voices.Contains(select) ? select : voices.FirstOrDefault();
        aiReady = was;
    }

    private async void AiToggleChanged(object sender, RoutedEventArgs e)
    {
        if (!aiReady) return;
        settings.AiEnabled = AiToggle.IsChecked == true;
        QueueSave();
        await ReloadAi();
    }

    private async void AiVoiceChanged(object sender, RoutedEventArgs e)
    {
        if (!aiReady) return;
        settings.AiVoice = AiVoices.SelectedItem as string;
        QueueSave();
        if (settings.AiEnabled) await ReloadAi();
    }

    /// <summary>Loads (or keeps) the selected voice and starts a fresh stream. AI controls are locked meanwhile.</summary>
    private async Task ReloadAi()
    {
        if (aiBusy) return;
        aiBusy = true;
        SetAiControls(false);
        try
        {
            SetAiStream(null);
            string? name = settings.AiEnabled ? AiVoices.SelectedItem as string : null;
            if (aiModels is not null && aiModels.VoiceName != name)
            {
                aiModels.Dispose();
                aiModels = null;
            }
            if (name is null) return;
            if (!RvcModels.Installed)
            {
                AiStatus.Text = "The AI engine files are missing from " + RvcModels.Folder + ".";
                return;
            }
            if (aiModels is null)
            {
                AiStatus.Text = "Loading " + name + "… (first start takes a few seconds)";
                aiModels = await Task.Run(() => new RvcModels(name));
            }
            var models = aiModels;
            int chunk = (int)settings.AiChunkMs;
            float transpose = (float)settings.AiTranspose;
            AiStatus.Text = "Warming up the GPU…";
            var stream = await Task.Run(() => new RvcVoice(models, chunk, transpose));
            if (closed) { stream.Dispose(); return; }
            SetAiStream(stream);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or Microsoft.ML.OnnxRuntime.OnnxRuntimeException
            or OutOfMemoryException or UnauthorizedAccessException)
        {
            aiModels?.Dispose();
            aiModels = null;
            AiStatus.Text = "AI voice could not start. " + ex.Message;
        }
        finally
        {
            aiBusy = false;
            SetAiControls(true);
            ShowAiState();
        }
    }

    private void SetAiStream(RvcVoice? stream)
    {
        var old = aiStream;
        aiStream = stream;
        engine?.SetAiVoice(stream);
        old?.Dispose();
    }

    private void SetAiControls(bool enabled)
    {
        AiToggle.IsEnabled = AiVoices.IsEnabled = AiAddButton.IsEnabled = AiDelayPanel.IsEnabled = enabled;
    }

    /// <summary>Called from the UI refresh timer.</summary>
    private void ShowAiState()
    {
        if (aiBusy) { AiBadge.Text = "LOADING"; return; }
        if (aiStream is { Fault: { } fault })
        {
            SetAiStream(null);
            AiStatus.Text = fault;
        }
        if (aiStream is { } s && aiModels is { } m)
        {
            double delay = s.ChunkMs + 70 + s.LastMs;
            AiBadge.Text = "LIVE";
            AiStatus.Text = $"{m.VoiceName} · {(m.Gpu ? "NVIDIA GPU" : "CPU (slow)")} · {s.LastMs:0} ms work per {s.ChunkMs} ms chunk · about {delay / 1000:0.00} s delay"
                + (s.Underruns > 0 ? $" · {s.Underruns} dropouts, raise Chunk" : "")
                + (engine is null ? " · press Start audio to use it" : "");
            return;
        }
        AiBadge.Text = "OFF";
        if (!settings.AiEnabled && !AiStatus.Text.StartsWith("AI voice could not", StringComparison.Ordinal))
            AiStatus.Text = RvcModels.Voices().Length == 0
                ? "No voices yet. Add an RVC voice model (.pth or .onnx)."
                : "Turn on to replace your voice with the selected AI voice. Needs about 2 GB of GPU memory.";
    }

    private async void AddAiVoice(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog
        {
            Title = "Add an RVC voice model",
            Filter = "RVC voice models|*.pth;*.onnx"
        };
        if (picker.ShowDialog(this) != true) return;
        string name = Path.GetFileNameWithoutExtension(picker.FileName);
        string target = Path.Combine(RvcModels.VoicesFolder, name + ".onnx");
        Directory.CreateDirectory(RvcModels.VoicesFolder);
        SetAiControls(false);
        try
        {
            if (Path.GetExtension(picker.FileName).Equals(".onnx", StringComparison.OrdinalIgnoreCase))
                File.Copy(picker.FileName, target, overwrite: true);
            else
            {
                AiStatus.Text = "Converting " + name + " for real-time use… (about a minute)";
                string? error = await ConvertPth(picker.FileName, target);
                if (error is not null)
                {
                    AiStatus.Text = "Could not convert this voice. " + error;
                    return;
                }
            }
            RefreshVoices(name);
            AiVoices.SelectedItem = name;
            settings.AiVoice = name;
            QueueSave();
            AiStatus.Text = name + " added." + (settings.AiEnabled ? "" : " Turn on AI voice to use it.");
            if (settings.AiEnabled) await ReloadAi();
        }
        catch (IOException ex) { AiStatus.Text = "Could not add the voice. " + ex.Message; }
        finally { SetAiControls(true); }
    }

    // shortcut: uses the Python converter installed in %USERPROFILE%\.tools\rvc-export on this PC; bundle it if Round Audio ships elsewhere.
    private static async Task<string?> ConvertPth(string source, string target)
    {
        string tools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".tools", "rvc-export");
        string python = Path.Combine(tools, "venv", "Scripts", "python.exe"), rvc = Path.Combine(tools, "rvc");
        if (!File.Exists(python) || !Directory.Exists(rvc))
            return "The .pth converter is not installed. Add an .onnx voice instead.";
        var info = new ProcessStartInfo(python)
        {
            WorkingDirectory = rvc,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        info.ArgumentList.Add(Path.Combine(tools, "export_rvc.py"));
        info.ArgumentList.Add(source);
        info.ArgumentList.Add(target);
        info.Environment["PYTHONPATH"] = rvc;
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        string stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await stdout;
        if (process.ExitCode == 0 && File.Exists(target)) return null;
        var last = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
        return last ?? "The converter exited with code " + process.ExitCode + ".";
    }

    private void OpenAiVoices(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(RvcModels.VoicesFolder);
        Open(RvcModels.VoicesFolder);
    }

    private void StopAi()
    {
        aiRestart.Stop();
        SetAiStream(null);
        aiModels?.Dispose();
        aiModels = null;
    }
}
