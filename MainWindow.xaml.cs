using Microsoft.Win32;
using NAudio.CoreAudioApi;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace RoundAudio;

public partial class MainWindow : Window
{
    private const int HotkeyBase = 100;
    private readonly MixerSettings settings = MixerSettings.Load();
    private readonly ClipBank pads = new();
    private readonly Slider gain, warmth, clarity, pitch, gate, compressor, padLevel, bass, treble;
    private readonly Button[] padButtons = new Button[MixerSettings.PadCount];
    private readonly Button[] removeButtons = new Button[MixerSettings.PadCount];
    private readonly Button[] editButtons = new Button[MixerSettings.PadCount];
    private readonly int[] clipLoads = new int[MixerSettings.PadCount];
    private readonly DispatcherTimer refresh = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer save = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private HwndSource? windowSource;
    private AudioDevice? chatCable;
    private AudioEngine? engine;
    private bool ready, closed, applyingPreset;

    public MainWindow()
    {
        InitializeComponent();
        refresh.Tick += (_, _) => { UpdateEngine(); PollPlayback(); ShowAiState(); ShowReplayState(); };
        save.Tick += (_, _) => { save.Stop(); Persist(); };

        gain = AddSlider(MainSliders, "Voice gain", " dB", -18, 18, settings.Gain);
        pitch = AddSlider(MoreSliders, "Pitch", " st", -12, 12, settings.Pitch,
            "Raise or lower your voice in semitones. Zero bypasses pitch processing.");
        warmth = AddSlider(MoreSliders, "Warmth", " dB", -9, 9, settings.Warmth);
        clarity = AddSlider(MoreSliders, "Clarity", " dB", -9, 9, settings.Clarity);
        gate = AddSlider(MainSliders, "Noise gate", "%", 0, 100, settings.Gate,
            "Reduces quiet background sound between words.");
        compressor = AddSlider(MainSliders, "Compression", "%", 0, 100, settings.Compression,
            "Softens loud parts of your voice.");
        padLevel = AddSlider(BoardSliders, "Clip volume", " dB", -30, 3, settings.PadLevel);
        bass = AddSlider(HeadsetSliders, "Bass", " dB", -12, 12, settings.Bass);
        treble = AddSlider(HeadsetSliders, "Treble", " dB", -12, 12, settings.Treble);

        SendToChat.IsChecked = settings.SendToChat;
        MuteMic.IsChecked = settings.MuteMic;
        MonitorMic.IsChecked = settings.MonitorMic;
        MonitorPads.IsChecked = settings.MonitorPads;
        Hotkeys.IsChecked = settings.Hotkeys;
        SetupTrackEditor();
        SetupVoiceFx();
        SetupAi();
        SetupReplay();
        for (int i = 0; i < MixerSettings.PadCount; i++)
            CreatePad(i);
        Scan();
        ready = true;
        SetupPlaybackControls();
        NavMic.IsChecked = true;
        UpdatePresetSelection();
        StateChanged += (_, _) =>
        {
            bool maximized = WindowState == WindowState.Maximized;
            MaximizeControl.Content = maximized ? "\uE923" : "\uE922";
            MaximizeControl.ToolTip = maximized ? "Restore" : "Maximize";
            System.Windows.Automation.AutomationProperties.SetName(MaximizeControl, (string)MaximizeControl.ToolTip);
        };

        SourceInitialized += (_, _) =>
        {
            windowSource = (HwndSource)PresentationSource.FromVisual(this);
            windowSource.AddHook(ReceiveHotkey);
            RegisterShortcuts();
        };
        Loaded += async (_, _) =>
        {
            refresh.Start();
            if ((settings.PcEqOnOpen || Environment.GetCommandLineArgs().Contains("--headset-eq")) && !ApoActive)
            {
                NavPhones.IsChecked = true;
                StartPcMix();
            }
            await Task.WhenAll(settings.Clips.Select((path, index) =>
                path is null ? Task.CompletedTask : LoadClip(index, path, restore: true)));
        };
        Closed += (_, _) =>
        {
            closed = true;
            StopPcMix();
            refresh.Stop();
            save.Stop();
            renderDelay.Stop();
            StopAi();
            StopReplay();
            UnregisterShortcuts();
            windowSource?.RemoveHook(ReceiveHotkey);
            StopEngine();
            Persist();
        };
    }

    private Slider AddSlider(Panel parent, string name, string unit, double minimum, double maximum,
        double value, string? hint = null, Action<double>? changed = null)
    {
        var label = new DockPanel();
        var number = new TextBlock { Foreground = (Brush)FindResource("Accent"), FontFamily = new FontFamily("Consolas") };
        DockPanel.SetDock(number, Dock.Right);
        label.Children.Add(number);
        label.Children.Add(new TextBlock { Text = name });
        parent.Children.Add(label);
        var slider = new Slider
        {
            Minimum = minimum, Maximum = maximum, Value = Math.Clamp(double.IsFinite(value) ? value : 0, minimum, maximum),
            ToolTip = hint
        };
        System.Windows.Automation.AutomationProperties.SetName(slider, name);
        parent.Children.Add(slider);
        string Format(double amount) => (amount > 0 && minimum < 0 ? "+" : "") + amount.ToString("0") + unit;
        number.Text = Format(slider.Value);
        slider.ValueChanged += (_, args) =>
        {
            number.Text = Format(args.NewValue);
            if (changed == null) UpdateControls(slider, args);
            else changed(args.NewValue);
        };
        return slider;
    }

    private void CreatePad(int index)
    {
        var panel = new DockPanel { Margin = new Thickness(0, 0, 7, 7) };
        var remove = new Button { Content = "×", ToolTip = "Remove clip", Padding = new Thickness(7, 5, 7, 5) };
        System.Windows.Automation.AutomationProperties.SetName(remove, $"Remove sound {index + 1}");
        remove.Click += (_, _) =>
        {
            clipLoads[index]++;
            renders[index]++;
            pads.Set(index, null);
            rawClips[index] = null;
            settings.Clips[index] = null;
            settings.PadEffects[index] = new TrackFx();
            if (editingPad == index) CloseTrackEditor();
            RenderPad(index);
            QueueSave();
        };
        DockPanel.SetDock(remove, Dock.Right);
        panel.Children.Add(remove);
        removeButtons[index] = remove;

        var add = new Button { Content = "…", ToolTip = "Choose or replace this clip", Padding = new Thickness(7, 5, 7, 5) };
        System.Windows.Automation.AutomationProperties.SetName(add, $"Choose sound {index + 1}");
        add.Click += async (_, _) => await ChooseClip(index);
        DockPanel.SetDock(add, Dock.Right);
        panel.Children.Add(add);

        var edit = new Button { Content = "", FontFamily = new FontFamily("Segoe MDL2 Assets"),
            ToolTip = "Edit track: speed, pitch, effects", Padding = new Thickness(9, 5, 9, 5) };
        System.Windows.Automation.AutomationProperties.SetName(edit, $"Edit track {index + 1}");
        edit.Click += (_, _) => EditTrack(index);
        DockPanel.SetDock(edit, Dock.Right);
        panel.Children.Add(edit);
        editButtons[index] = edit;

        var pad = new Button { HorizontalContentAlignment = HorizontalAlignment.Left, MinHeight = 74,
            Padding = new Thickness(14, 8, 14, 8) };
        pad.Background = new SolidColorBrush(Color.FromRgb(49, 47, 49));
        pad.Foreground = Brushes.White;
        pad.Click += async (_, _) =>
        {
            if (rawClips[index] is null)
                await ChooseClip(index);
            else
                PlayPad(index);
        };
        padButtons[index] = pad;
        panel.Children.Add(pad);
        PadGrid.Children.Add(panel);
        RenderPad(index);
    }

    private async Task ChooseClip(int index)
    {
        var picker = new OpenFileDialog
        {
            Title = "Choose a soundboard clip",
            Filter = "Audio clips|*.wav;*.mp3;*.flac;*.m4a;*.aac;*.aiff;*.aif;*.wma|All files|*.*"
        };
        if (picker.ShowDialog(this) == true)
            await LoadClip(index, picker.FileName, restore: false);
    }

    private async Task LoadClip(int index, string file, bool restore)
    {
        int version = ++clipLoads[index];
        try
        {
            var raw = await Task.Run(() => ClipBank.Decode(file));
            if (closed || version != clipLoads[index])
                return;
            rawClips[index] = raw;
            pads.Set(index, null);
            settings.Clips[index] = file;
            RenderPad(index);
            QueueSave();
            if (editingPad == index) EditTrack(index);
            await RenderTrack(index);
        }
        catch (Exception ex)
        {
            if (closed || version != clipLoads[index])
                return;
            if (restore)
                RenderPad(index);
            else
                MessageBox.Show(this, "The clip could not be loaded. " + ex.Message, "Soundboard", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private void RenderPad(int index)
    {
        string? file = settings.Clips[index];
        bool loaded = rawClips[index] is not null;
        var title = new TextBlock
        {
            Text = file is null ? "Add sound" : Path.GetFileNameWithoutExtension(file),
            TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeights.SemiBold
        };
        var shortcut = new TextBlock
        {
            Text = file is not null && !loaded && IsLoaded ? "Unavailable"
                : $"Ctrl+Shift+F{index + 1}" + (loaded && !settings.PadEffects[index].IsNeutral ? "  ·  FX" : ""),
            Foreground = new SolidColorBrush(Color.FromRgb(255, 175, 139)),
            FontSize = 11
        };
        var label = new StackPanel();
        label.Children.Add(title);
        label.Children.Add(shortcut);
        padButtons[index].Content = label;
        padButtons[index].ToolTip = file ?? "Choose an audio clip";
        System.Windows.Automation.AutomationProperties.SetName(padButtons[index], title.Text);
        removeButtons[index].IsEnabled = file is not null;
        editButtons[index].IsEnabled = loaded;
    }

    private void PlayPad(int index)
    {
        if (engine is null)
            SetStatus("Start audio to play clips.", false);
        else
            pads.Trigger(index);
    }

    private void StopPads(object sender, RoutedEventArgs e) => pads.Stop();

    private void Scan()
    {
        try
        {
            var inputs = AudioDevice.List(DataFlow.Capture);
            var outputs = AudioDevice.List(DataFlow.Render);
            chatCable = inputs.Any(d => d.IsCable("Output")) ? outputs.FirstOrDefault(d => d.IsCable("Input")) : null;
            var mics = inputs.Where(d => !d.Virtual).ToArray();
            var headsets = outputs.Where(d => !d.Virtual).ToArray();
            MicDevice.ItemsSource = mics;
            HeadsetDevice.ItemsSource = headsets;
            MicDevice.SelectedItem = Pick(mics, settings.MicId, DataFlow.Capture);
            HeadsetDevice.SelectedItem = Pick(headsets, settings.HeadsetId, DataFlow.Render);
        }
        catch (Exception ex)
        {
            SetStatus("Could not list audio devices. " + ex.Message, false);
        }
        ShowCableStatus();
        if (ready) UpdatePage();
    }

    private static AudioDevice? Pick(AudioDevice[] devices, string? previous, DataFlow flow)
    {
        if (previous is not null)
            return devices.FirstOrDefault(d => d.Id == previous);
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.HasDefaultAudioEndpoint(flow, Role.Communications)
            ? enumerator.GetDefaultAudioEndpoint(flow, Role.Communications) : null;
        return devices.FirstOrDefault(d => d.Id == device?.ID)
            ?? devices.FirstOrDefault(d => d.Name.Contains("Headset", StringComparison.OrdinalIgnoreCase))
            ?? devices.FirstOrDefault();
    }

    private void RefreshDevices(object sender, RoutedEventArgs e)
    {
        StopEngine();
        ready = false;
        Scan();
        ready = true;
    }

    private void ShowCableStatus()
    {
        MicRouteHint.Text = chatCable is null ? "Apps currently use your physical mic. For processed voice, set up VB-CABLE in Routing." : "Processed mic for Discord / OBS: CABLE Output. Start audio to send the mix.";
        CableButton.Visibility = chatCable is null ? Visibility.Visible : Visibility.Collapsed;
        CableStatus.Text = SendToChat.IsChecked != true
            ? "Headset preview is available. Enable voice chat when you’re ready."
            : chatCable is null
                ? "Headset preview is available. Install VB-CABLE to send audio to apps, then refresh devices."
                : "In Discord or your game, choose CABLE Output as the microphone.";
    }

    private void DeviceChanged(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;
        if (ReferenceEquals(sender, MicDevice))
            settings.MicId = (MicDevice.SelectedItem as AudioDevice)?.Id;
        if (ReferenceEquals(sender, HeadsetDevice))
            settings.HeadsetId = (HeadsetDevice.SelectedItem as AudioDevice)?.Id;
        if (ReferenceEquals(sender, HeadsetDevice) && pcPlayback is not null)
        {
            StopPcMix();
            settings.PcEqOnOpen = false;
        }
        if (ReferenceEquals(sender, HeadsetDevice))
            ShowEqRoute();
        settings.SendToChat = SendToChat.IsChecked == true;
        if (engine is not null)
        {
            StopEngine();
            SetStatus("Device settings changed. Start audio to apply them.", false);
        }
        ShowCableStatus();
        QueueSave();
    }

    private void ToggleEngine(object sender, RoutedEventArgs e)
    {
        if (engine is not null)
        {
            StopEngine();
            return;
        }
        var microphone = MicDevice.SelectedItem as AudioDevice;
        var headphones = HeadsetDevice.SelectedItem as AudioDevice;
        var cable = settings.SendToChat ? chatCable : null;
        if (microphone is null || (headphones is null && cable is null))
        {
            SetStatus("Choose an available microphone and headset.", false);
            return;
        }

        var candidate = new AudioEngine();
        try
        {
            pads.Stop();
            candidate.Start(microphone, headphones, cable, pads, MixControls.From(settings));
            engine = candidate;
            engine.SetAiVoice(aiStream);
            EngineButton.Content = "Stop audio";
            ScanButton.IsEnabled = false;
            SetStatus(cable is null
                ? "Preview is live · only your headset gets this mix"
                : "Voice chat mix is live · select CABLE Output", true);
        }
        catch (Exception ex)
        {
            candidate.Dispose();
            SetStatus("Could not start audio. " + ex.Message, false);
        }
    }

    private void StopEngine()
    {
        engine?.Dispose();
        engine = null;
        pads.Stop();
        EngineButton.Content = "Start audio";
        ScanButton.IsEnabled = true;
        MicMeter.Value = 0;
        LevelValue.Text = "−∞ dBFS";
        History.Clear();
        SetStatus("Offline", false);
    }

    private void UpdateEngine()
    {
        if (engine is null)
            return;
        if (engine.Fault is { } fault)
        {
            StopEngine();
            SetStatus(fault + " Reconnect it, refresh devices, then start audio.", false);
            return;
        }
        if (engine.MonitorFault is { } monitorFault)
            SetStatus(monitorFault + " Voice chat is still live.", false);
        float peak = engine.Peak;
        double db = peak > 0 ? 20 * Math.Log10(peak) : -100;
        LevelValue.Text = db < -60 ? "−∞ dBFS" : $"{db:0.0} dBFS";
        History.Push(db);
        double level = peak <= 0 ? 0 : Math.Clamp((20 * Math.Log10(peak) + 50) / 50, 0, 1);
        MicMeter.Value = Math.Max(level, MicMeter.Value * 0.83);
    }

    private void SetStatus(string text, bool live)
    {
        EngineStatus.Text = text;
        EngineStatus.ToolTip = text;
        EngineStatus.Foreground = (Brush)FindResource(live ? "Accent" : "Muted");
    }

    private void UpdateControls(object sender, RoutedEventArgs e)
    {
        if (!ready || applyingPreset)
            return;
        foreach (var (slider, _, store) in voiceControls)
            store(settings, slider.Value);
        settings.PadLevel = padLevel.Value;
        settings.Bass = bass.Value;
        settings.Treble = treble.Value;
        settings.MuteMic = MuteMic.IsChecked == true;
        settings.MonitorMic = MonitorMic.IsChecked == true;
        settings.MonitorPads = MonitorPads.IsChecked == true;
        settings.Hotkeys = Hotkeys.IsChecked == true;
        if (ReferenceEquals(sender, Hotkeys))
            RegisterShortcuts();
        engine?.Update(MixControls.From(settings));
        UpdatePresetSelection();
        QueueSave();
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (ready) UpdatePage();
    }

    private void UpdatePage()
    {
        bool mic = NavMic.IsChecked == true, padsPage = NavPads.IsChecked == true, phones = NavPhones.IsChecked == true;
        MicPage.Visibility = mic ? Visibility.Visible : Visibility.Collapsed;
        PadsPage.Visibility = padsPage ? Visibility.Visible : Visibility.Collapsed;
        PhonesPage.Visibility = phones ? Visibility.Visible : Visibility.Collapsed;
        DevicesPage.Visibility = NavDevices.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PageTitle.Text = mic ? "Microphone" : padsPage ? "Soundboard" : phones ? "Headset" : "Routing";
        PageSubtitle.Text = mic ? (MicDevice.SelectedItem as AudioDevice)?.Name ?? "Select an input in Routing."
            : phones ? (HeadsetDevice.SelectedItem as AudioDevice)?.Name ?? "Select a headset in Routing."
            : padsPage ? "Load songs and clips up to 10 minutes, or clip audio from your PC. Click a pad or use its shortcut to play."
            : "Connect your microphone, headset and voice chat mix.";
        PageScroll.ScrollToHome();
    }

    private void CaptionClick(object sender, RoutedEventArgs e)
    {
        if (sender == CloseControl) SystemCommands.CloseWindow(this);
        else if (sender == MinimizeControl) SystemCommands.MinimizeWindow(this);
        else if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }

    private void QueueSave()
    {
        save.Stop();
        save.Start();
    }

    private void Persist()
    {
        try
        {
            settings.Save();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetStatus("Could not save settings. " + ex.Message, false);
        }
    }

    private void OpenCable(object sender, RoutedEventArgs e) => Open("https://vb-audio.com/Cable/");
    private void OpenSoundSettings(object sender, RoutedEventArgs e) => Open("ms-settings:sound");

    private void Open(string target)
    {
        try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception ex) { SetStatus(ex.Message, false); }
    }

    private void RegisterShortcuts()
    {
        if (windowSource is null)
            return;
        UnregisterShortcuts();
        HotkeyStatus.Text = "";
        const uint ControlShiftNoRepeat = 0x0002 | 0x0004 | 0x4000;
        var unavailable = new List<string>();
        // The clip shortcut works even with pad shortcuts off: you clip from inside a game.
        if (!RegisterHotKey(windowSource.Handle, ClipHotkey, ControlShiftNoRepeat, 0x7B))
            unavailable.Add("F12 (clip)");
        if (!settings.Hotkeys)
        {
            if (unavailable.Count > 0) HotkeyStatus.Text = "Ctrl+Shift+F12 is already used by another app.";
            return;
        }
        for (int i = 0; i < MixerSettings.PadCount; i++)
            if (!RegisterHotKey(windowSource.Handle, HotkeyBase + i, ControlShiftNoRepeat, (uint)(0x70 + i)))
                unavailable.Add($"F{i + 1}");
        if (unavailable.Count > 0)
            HotkeyStatus.Text = "Shortcuts already in use for " + string.Join(", ", unavailable) + ".";
    }

    private void UnregisterShortcuts()
    {
        if (windowSource is null)
            return;
        for (int i = 0; i < MixerSettings.PadCount; i++)
            UnregisterHotKey(windowSource.Handle, HotkeyBase + i);
        UnregisterHotKey(windowSource.Handle, ClipHotkey);
    }

    private IntPtr ReceiveHotkey(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmHotkey = 0x0312;
        if (message != WmHotkey)
            return IntPtr.Zero;
        if (wParam.ToInt32() == ClipHotkey)
        {
            _ = ClipReplay();
            handled = true;
            return IntPtr.Zero;
        }
        int pad = wParam.ToInt32() - HotkeyBase;
        if (pad >= 0 && pad < MixerSettings.PadCount && pads.Get(pad) is not null && engine is not null)
        {
            PlayPad(pad);
            handled = true;
        }
        return IntPtr.Zero;
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint virtualKey);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}

