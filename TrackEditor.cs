using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace RoundAudio;

public sealed class ClipWave : FrameworkElement
{
    private float[]? samples;
    private StreamGeometry? shape; // cached for (samples, width): a 10-minute clip is 29 M frames
    private int shapeColumns;
    private double shapeHeight;
    private int dragging; // 0 none, 1 start handle, 2 end handle
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(65, 66, 68)), 1);
    private static readonly Brush WaveFill = new SolidColorBrush(Color.FromRgb(255, 146, 102));
    private static readonly Brush Outside = new SolidColorBrush(Color.FromArgb(175, 37, 38, 40));
    private static readonly Pen HandlePen = new(new SolidColorBrush(Color.FromRgb(250, 238, 227)), 2);

    /// <summary>Shows draggable crop handles; positions are fractions of the clip (0..1).</summary>
    public bool Croppable { get; set; }
    public double CropStart { get; private set; }
    public double CropEnd { get; private set; } = 1;
    public event Action? CropChanged, CropCommitted;

    public void Show(float[]? clip)
    {
        if (!ReferenceEquals(clip, samples)) shape = null;
        samples = clip;
        InvalidateVisual();
    }

    public void SetCrop(double start, double end)
    {
        CropStart = Math.Clamp(start, 0, 1);
        CropEnd = Math.Clamp(end, CropStart, 1);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!Croppable || samples is null || ActualWidth < 2) return;
        double x = e.GetPosition(this).X / ActualWidth;
        dragging = Math.Abs(x - CropStart) <= Math.Abs(x - CropEnd) ? 1 : 2;
        CaptureMouse();
        Drag(x);
        e.Handled = true;
    }

    protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
    {
        if (Croppable) Cursor = System.Windows.Input.Cursors.SizeWE;
        if (dragging != 0) Drag(e.GetPosition(this).X / ActualWidth);
    }

    protected override void OnMouseLeftButtonUp(System.Windows.Input.MouseButtonEventArgs e)
    {
        if (dragging == 0) return;
        dragging = 0;
        ReleaseMouseCapture();
        CropCommitted?.Invoke();
    }

    private void Drag(double x)
    {
        x = Math.Clamp(x, 0, 1);
        if (dragging == 1) CropStart = Math.Min(x, CropEnd - 0.001);
        else CropEnd = Math.Max(x, CropStart + 0.001);
        CropStart = Math.Max(0, CropStart);
        CropEnd = Math.Min(1, CropEnd);
        InvalidateVisual();
        CropChanged?.Invoke();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight, mid = height / 2;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, width, height));
        dc.DrawLine(GridPen, new Point(0, mid), new Point(width, mid));
        for (int i = 1; i < 8; i++)
            dc.DrawLine(GridPen, new Point(i * width / 8, 0), new Point(i * width / 8, height));
        if (samples is not { Length: > 1 } || width < 2) return;
        int columns = (int)width;
        if (shape is null || shapeColumns != columns || shapeHeight != height)
        {
            shape = BuildShape(samples, columns, mid);
            (shapeColumns, shapeHeight) = (columns, height);
        }
        dc.DrawGeometry(WaveFill, null, shape);
        if (!Croppable) return;
        double a = CropStart * width, b = CropEnd * width;
        dc.DrawRectangle(Outside, null, new Rect(0, 0, a, height));
        dc.DrawRectangle(Outside, null, new Rect(b, 0, Math.Max(0, width - b), height));
        dc.DrawLine(HandlePen, new Point(a, 0), new Point(a, height));
        dc.DrawLine(HandlePen, new Point(b, 0), new Point(b, height));
    }

    private static StreamGeometry BuildShape(float[] samples, int columns, double mid)
    {
        int frames = samples.Length / 2;
        var shape = new StreamGeometry();
        using (var g = shape.Open())
        {
            var bottom = new Point[columns];
            for (int col = 0; col < columns; col++)
            {
                int from = (int)((long)col * frames / columns), to = Math.Max(from + 1, (int)((long)(col + 1) * frames / columns));
                float hi = 0, lo = 0;
                for (int f = from; f < to && f < frames; f++)
                {
                    float s = (samples[f * 2] + samples[f * 2 + 1]) / 2;
                    if (s > hi) hi = s;
                    if (s < lo) lo = s;
                }
                var top = new Point(col, mid - Math.Min(1, hi) * mid * 0.95);
                bottom[col] = new Point(col, mid - Math.Max(-1, lo) * mid * 0.95);
                if (col == 0) g.BeginFigure(top, true, true);
                else g.LineTo(top, true, false);
            }
            for (int col = columns - 1; col >= 0; col--) g.LineTo(bottom[col], true, false);
        }
        shape.Freeze();
        return shape;
    }
}

public partial class MainWindow
{
    private readonly float[]?[] rawClips = new float[MixerSettings.PadCount][];
    private readonly int[] renders = new int[MixerSettings.PadCount];
    private readonly List<(Slider Slider, Func<TrackFx, double> Get)> trackSliders = [];
    private readonly DispatcherTimer renderDelay = new() { Interval = TimeSpan.FromMilliseconds(160) };
    private int editingPad = -1;
    private bool loadingTrack;

    private TrackFx EditingFx => settings.PadEffects[editingPad];

    private void SetupTrackEditor()
    {
        renderDelay.Tick += async (_, _) => { renderDelay.Stop(); if (editingPad >= 0) await RenderTrack(editingPad); };
        SourceWave.CropChanged += () =>
        {
            if (editingPad < 0) return;
            EditingFx.Start = SourceWave.CropStart * 100;
            EditingFx.End = SourceWave.CropEnd * 100;
            ShowCrop();
        };
        SourceWave.CropCommitted += () => { if (editingPad >= 0) TrackChanged(); };
        void Add(Panel panel, string name, string unit, double min, double max, Func<TrackFx, double> get,
            Action<TrackFx, double> set, string? hint = null)
        {
            var slider = AddSlider(panel, name, unit, min, max, get(new TrackFx()), hint, v =>
            {
                if (loadingTrack || editingPad < 0) return;
                set(EditingFx, v);
                TrackChanged();
            });
            trackSliders.Add((slider, get));
        }

        Add(ClipDevice, "Volume", " dB", -24, 12, f => f.Volume, (f, v) => f.Volume = v);
        Add(ClipDevice, "Pan", "", -100, 100, f => f.Pan, (f, v) => f.Pan = v, "Left / right balance.");
        Add(ClipDevice, "Speed", "%", 50, 200, f => f.Speed, (f, v) => f.Speed = v,
            "Tape speed. Slower is longer and deeper, faster is shorter and higher.");
        Add(ClipDevice, "Pitch", " st", -12, 12, f => f.Pitch, (f, v) => f.Pitch = v,
            "Changes pitch in semitones without changing length.");
        Add(ClipDevice, "Fade in", " ms", 0, 2000, f => f.FadeIn, (f, v) => f.FadeIn = v);
        Add(ClipDevice, "Fade out", " ms", 0, 2000, f => f.FadeOut, (f, v) => f.FadeOut = v);
        Add(ToneDevice, "Low cut", " Hz", 20, 1000, f => f.LowCut, (f, v) => f.LowCut = v, "20 Hz = off.");
        Add(ToneDevice, "High cut", " kHz", 1, 20, f => f.HighCut, (f, v) => f.HighCut = v, "20 kHz = off.");
        Add(ToneDevice, "Bass boost", " dB", 0, 18, f => f.Bass, (f, v) => f.Bass = v);
        Add(ToneDevice, "Drive", "%", 0, 100, f => f.Drive, (f, v) => f.Drive = v, "Saturation and distortion.");
        Add(ToneDevice, "Bitcrush", "%", 0, 100, f => f.Crush, (f, v) => f.Crush = v, "Lo-fi bit and sample-rate reduction.");
        Add(SpaceDevice, "Echo mix", "%", 0, 100, f => f.EchoMix, (f, v) => f.EchoMix = v);
        Add(SpaceDevice, "Echo time", " ms", 40, 1000, f => f.EchoTime, (f, v) => f.EchoTime = v);
        Add(SpaceDevice, "Echo feedback", "%", 0, 90, f => f.EchoFeedback, (f, v) => f.EchoFeedback = v);
        Add(SpaceDevice, "Reverb mix", "%", 0, 100, f => f.ReverbMix, (f, v) => f.ReverbMix = v);
        Add(SpaceDevice, "Reverb size", "%", 0, 100, f => f.ReverbSize, (f, v) => f.ReverbSize = v);

        foreach (var (name, apply) in TrackFx.Presets)
        {
            var button = new Button { Content = name, Margin = new Thickness(0, 0, 6, 6) };
            button.Click += (_, _) =>
            {
                if (editingPad < 0) return;
                var fx = new TrackFx { Start = EditingFx.Start, End = EditingFx.End }; // presets keep your crop
                apply(fx);
                settings.PadEffects[editingPad] = fx;
                LoadTrackControls();
                TrackChanged();
            };
            TrackPresets.Children.Add(button);
        }
    }

    private void EditTrack(int index)
    {
        if (rawClips[index] is null) return;
        editingPad = index;
        TrackEditor.Visibility = Visibility.Visible;
        TrackTitle.Text = $"Track {index + 1} · {System.IO.Path.GetFileNameWithoutExtension(settings.Clips[index])}";
        SourceWave.Show(rawClips[index]);
        LoadTrackControls();
        ShowTrack(pads.Get(index));
        TrackEditor.BringIntoView();
    }

    private void LoadTrackControls()
    {
        loadingTrack = true;
        foreach (var (slider, get) in trackSliders) slider.Value = get(EditingFx);
        TrackReverse.IsChecked = EditingFx.Reverse;
        SourceWave.SetCrop(EditingFx.Start / 100, EditingFx.End / 100);
        ShowCrop();
        loadingTrack = false;
    }

    private void ShowCrop()
    {
        double seconds = (rawClips[editingPad]?.Length ?? 0) / 2.0 / CaptureBuffer.Rate;
        static string Time(double s) => $"{(int)s / 60}:{s % 60:00.0}";
        double a = SourceWave.CropStart * seconds, b = SourceWave.CropEnd * seconds;
        CropInfo.Text = $"{Time(a)} – {Time(b)}  ·  {Time(b - a)} of {Time(seconds)}";
    }

    private void ShowTrack(float[]? clip)
    {
        TrackWave.Show(clip);
        TrackInfo.Text = clip is null ? "Rendering…" : $"{clip.Length / 2.0 / CaptureBuffer.Rate:0.00} s";
    }

    private void TrackChanged()
    {
        QueueSave();
        renderDelay.Stop();
        renderDelay.Start();
        TrackInfo.Text = "Rendering…";
    }

    private void ReverseChanged(object sender, RoutedEventArgs e)
    {
        if (loadingTrack || editingPad < 0) return;
        EditingFx.Reverse = TrackReverse.IsChecked == true;
        TrackChanged();
    }

    private void ResetTrack(object sender, RoutedEventArgs e)
    {
        if (editingPad < 0) return;
        settings.PadEffects[editingPad] = new TrackFx();
        LoadTrackControls();
        TrackChanged();
    }

    private void PreviewTrack(object sender, RoutedEventArgs e)
    {
        if (editingPad >= 0 && pads.Get(editingPad) is not null) PlayPad(editingPad);
    }

    private void CloseTrack(object sender, RoutedEventArgs e) => CloseTrackEditor();

    private void CloseTrackEditor()
    {
        renderDelay.Stop();
        editingPad = -1;
        TrackEditor.Visibility = Visibility.Collapsed;
    }

    private async Task RenderTrack(int index)
    {
        var raw = rawClips[index];
        if (raw is null) return;
        renders[index]++;
        int version = renders[index];
        var fx = settings.PadEffects[index].Clone();
        float[] clip;
        try { clip = await Task.Run(() => TrackFx.Render(raw, fx)); }
        catch (Exception ex)
        {
            if (version == renders[index]) SetStatus($"Track {index + 1} could not render. " + ex.Message, false);
            return;
        }
        if (closed || version != renders[index] || !ReferenceEquals(raw, rawClips[index])) return;
        pads.Set(index, clip);
        RenderPad(index);
        if (index == editingPad) ShowTrack(clip);
    }
}
