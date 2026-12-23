using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Simd = System.Numerics.Vector;
using Samples = System.Numerics.Vector<float>;

namespace TakeRoom;

/// <summary>Times are always stereo frames on the 48 kHz project clock.</summary>
public sealed class Timeline : FrameworkElement
{
    const int Rate = 48000, Ruler = 22, Block = 256;
    static readonly Typeface Digits = new("Consolas");
    static readonly int[] Intervals = { 1, 2, 5, 10, 15, 20, 30, 60, 120, 180, 300, 600, 900, 1800, 3600 };
    static readonly Brush Background = Paint("#15191F"), Rule = Paint("#2B3038"),
        Grid = Paint("#232931"), Labels = Paint("#9CA6B3"), Ivory = Paint("#F3F5F7"),
        Music = Paint("#59D7BA"), MusicPeak = Paint("#377C70"),
        Vocal = Paint("#FF7968"), VocalPeak = Paint("#A5514B"), Bubble = Paint("#39434F");

    static Brush Paint(string rgb)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(rgb));
        brush.Freeze();
        return brush;
    }

    // Cache peak and mean-square power, so seeking, resizing and offset edits
    // never have to scan the original PCM again.
    sealed class Envelope
    {
        public readonly float[] Source, Peaks, Power;
        public int Length => Source.Length / 2;

        public Envelope(float[] source)
        {
            Source = source;
            Peaks = new float[(Length + Block - 1) / Block];
            Power = new float[Peaks.Length];
            for (int b = 0; b < Peaks.Length; ++b)
            {
                int first = b * Block * 2, end = Math.Min(first + Block * 2, Length * 2);
                var peaks = Samples.Zero;
                var squares = Samples.Zero;
                int i = first;
                for (; i <= end - Samples.Count; i += Samples.Count)
                {
                    var v = new Samples(source, i);
                    peaks = Simd.Max(peaks, Simd.Abs(v));
                    squares += v * v;
                }
                float peak = 0, power = Simd.Sum(squares);
                for (int j = 0; j < Samples.Count; ++j) peak = Math.Max(peak, peaks[j]);
                for (; i < end; ++i)
                {
                    peak = Math.Max(peak, Math.Abs(source[i]));
                    power += source[i] * source[i];
                }
                Peaks[b] = float.IsFinite(peak) ? Math.Min(1, peak) : 0;
                Power[b] = float.IsFinite(power) ? power / (end - first) : 0;
            }
        }

        public static Envelope? Use(Envelope? previous, float[]? pcm) =>
            pcm == null || pcm.Length < 2 ? null :
            previous?.Source == pcm ? previous : new Envelope(pcm);
    }

    Envelope? _music, _voice;
    readonly List<(int Frame, float Peak)> _live = new();
    int _offset, _position, _recordOrigin;
    bool _recording, _canSeek = true;
    double? _hover;
    DrawingGroup? _drawing;
    (Size Size, double Scale, int Duration) _cacheKey;

    public event Action<int>? Seek;
    public bool CanSeek
    {
        get => _canSeek;
        set { if (value != _canSeek) { _canSeek = value; UpdateInteraction(); } }
    }

    public Timeline() => ClipToBounds = true;

    public void SetTracks(float[]? backing, float[]? voice, int voiceStartFrame)
    {
        _music = Envelope.Use(_music, backing);
        _voice = Envelope.Use(_voice, voice);
        _offset = voiceStartFrame;
        _drawing = null;
        UpdateInteraction();
    }

    public void SetOffset(int voiceStartFrame)
    {
        if (_offset == voiceStartFrame) return;
        _offset = voiceStartFrame;
        _drawing = null;
        InvalidateVisual();
    }

    public void SetCursor(int positionFrame)
    {
        if (_position == positionFrame) return;
        _position = Math.Max(0, positionFrame);
        InvalidateVisual();
    }

    public void SetRecording(bool recording)
    {
        if (_recording == recording) return;
        _recording = recording;
        _live.Clear();
        _recordOrigin = _position;
        _drawing = null;
        UpdateInteraction();
    }

    public void PushPeak(int positionFrame, float peak)
    {
        if (!_recording || positionFrame < 0 || !float.IsFinite(peak)) return;
        if (_live.Count == 0) _recordOrigin = Math.Clamp(_recordOrigin, Math.Max(0, positionFrame - Rate / 10), positionFrame);
        peak = Math.Clamp(peak, 0, 1);
        if (_live.Count == 0 || positionFrame > _live[^1].Frame) _live.Add((positionFrame, peak));
        else if (peak > _live[^1].Peak) _live[^1] = (_live[^1].Frame, peak);
        SetCursor(positionFrame);
    }

    int Duration
    {
        get
        {
            int music = _music?.Length ?? 0;
            if (!_recording) return Math.Max(music, _voice == null ? 0 : _offset + _voice.Length);
            // A cappella takes, and tails past the accompaniment, grow in steps.
            if (music > 0 && _position <= music) return music;
            const int step = 15 * Rate;
            return music + (1 + (_position - music) / step) * step;
        }
    }

    bool Interactive => CanSeek && !_recording && Duration > 0;

    void UpdateInteraction()
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        _hover = null;
        Cursor = Interactive ? Cursors.Hand : null;
        InvalidateVisual();
    }

    void Hover(MouseEventArgs e)
    {
        double x = Math.Clamp(e.GetPosition(this).X, 0, ActualWidth);
        if (_hover == x) return;
        _hover = x;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Interactive) Hover(e);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        if (!IsMouseCaptured) { _hover = null; InvalidateVisual(); }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (Interactive && CaptureMouse()) { Hover(e); e.Handled = true; }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsMouseCaptured) return;
        int frame = FrameAt(e.GetPosition(this).X);
        ReleaseMouseCapture();
        e.Handled = true;
        if (Interactive) Seek?.Invoke(frame);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (!IsMouseOver) _hover = null;
        InvalidateVisual();
    }

    int FrameAt(double x) => ActualWidth > 0 ? (int)Math.Round(Math.Clamp(x / ActualWidth, 0, 1) * Duration) : 0;
    static string Stamp(int seconds) => $"{seconds / 60:00}:{seconds % 60:00}";
    static FormattedText Text(string s, Brush ink, double scale) =>
        new(s, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Digits, 11, ink, scale);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 2 || h <= Ruler) return;
        double scale = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        double pixel = 1 / scale, lane = (h - Ruler) / 2;
        int duration = Duration, columns = (int)Math.Ceiling(w * scale);
        var key = (RenderSize, scale, duration);
        if (_drawing == null || _cacheKey != key)
        {
            _cacheKey = key;
            _drawing = new DrawingGroup();
            using (var layer = _drawing.Open())
            {
                layer.DrawRectangle(Background, null, new Rect(RenderSize));
                DrawRuler(layer, duration, scale);
                foreach (double y in new[] { Ruler, Ruler + lane / 2, Ruler + lane, Ruler + 1.5 * lane })
                    layer.DrawRectangle(Rule, null, new Rect(0, Math.Floor(y * scale) / scale, w, pixel));
                if (duration > 0)
                {
                    DrawTrack(layer, _music, 0, duration, columns, Ruler + lane / 2, lane, MusicPeak, Music);
                    if (!_recording)
                        DrawTrack(layer, _voice, _offset, duration, columns, Ruler + 1.5 * lane, lane, VocalPeak, Vocal);
                }
            }
            _drawing.Freeze();
        }
        dc.DrawDrawing(_drawing);
        if (duration == 0) return;
        if (_recording && _live.Count > 0)
        {
            var amplitudes = new float[columns];
            double ratio = (double)columns / duration;
            int first = (int)(_recordOrigin * ratio);
            foreach (var (frame, peak) in _live)
            {
                int end = (int)(frame * ratio);
                for (int i = first; i <= end && i < columns; ++i)
                    amplitudes[i] = Math.Max(amplitudes[i], peak);
                first = end;
            }
            DrawShape(dc, amplitudes, Ruler + 1.5 * lane, lane, Vocal);
        }

        double x = IsMouseCaptured && _hover.HasValue ? _hover.Value : (double)_position * w / duration;
        x = Math.Clamp(Math.Floor(x * scale) / scale, 0, w - pixel);
        dc.DrawRectangle(Ivory, null, new Rect(x, 0, pixel, h));
        x += pixel / 2;
        var tip = new StreamGeometry();
        using (var p = tip.Open())
        {
            p.BeginFigure(new Point(x - 5, 0), true, true);
            p.LineTo(new Point(x + 5, 0), false, false);
            p.LineTo(new Point(x, 6), false, false);
        }
        dc.DrawGeometry(Ivory, null, tip);
        if (_hover is double hover && Interactive)
        {
            if (!IsMouseCaptured)
                dc.DrawRectangle(Labels, null, new Rect(Math.Floor(hover * scale) / scale, Ruler, pixel, h - Ruler));
            int tenths = (int)Math.Round(FrameAt(hover) / (Rate / 10d));
            var label = Text($"{Stamp(tenths / 10)}.{tenths % 10}", Ivory, scale);
            double width = label.Width + 12, left = Math.Clamp(hover - width / 2, 0, Math.Max(0, w - width));
            dc.DrawRoundedRectangle(Bubble, null, new Rect(left, 1, width, Ruler - 2), 4, 4);
            dc.DrawText(label, new Point(left + 6, (Ruler - label.Height) / 2));
        }
    }

    void DrawRuler(DrawingContext dc, int duration, double scale)
    {
        double w = ActualWidth, seconds = (double)duration / Rate;
        int step = Intervals.FirstOrDefault(n => w * n >= seconds * 68, Intervals[^1]);
        for (int t = 0; t <= seconds; t += step)
        {
            double x = seconds == 0 ? 0 : Math.Floor(w * scale * t / seconds) / scale;
            if (t > 0) dc.DrawRectangle(Grid, null, new Rect(x, Ruler - 5, 1 / scale, ActualHeight - Ruler + 5));
            if (x + 40 > w) continue;
            var label = Text(Stamp(t), Labels, scale);
            dc.DrawText(label, new Point(x + 5, (Ruler - label.Height) / 2));
        }
    }

    void DrawTrack(DrawingContext dc, Envelope? src, int offset, int duration, int columns,
        double center, double lane, Brush outer, Brush inner)
    {
        if (src == null) return;
        var peaks = new float[columns];
        var body = new float[columns];
        double span = (double)duration / columns;
        for (int i = 0; i < columns; ++i)
        {
            int start = Math.Max(0, (int)(i * span) - offset);
            int end = Math.Min(src.Length, (int)Math.Ceiling((i + 1) * span) - offset);
            if (end <= start) continue;
            int a = start / Block, b = (end + Block - 1) / Block;
            float max = 0, power = 0;
            for (int j = a; j < b; ++j)
            {
                max = Math.Max(max, src.Peaks[j]);
                power += src.Power[j];
            }
            peaks[i] = max;
            body[i] = Math.Min(max, MathF.Sqrt(power / (b - a)) * 1.6f);
        }
        DrawShape(dc, peaks, center, lane, outer);
        DrawShape(dc, body, center, lane, inner);
    }

    void DrawShape(DrawingContext dc, float[] values, double center, double lane, Brush ink)
    {
        // A compressed display scale keeps quiet unprocessed vocals legible.
        double spacing = ActualWidth / values.Length;
        var path = new StreamGeometry();
        using (var p = path.Open())
        {
            p.BeginFigure(new Point(0, center), true, true);
            for (int i = 0; i < values.Length; ++i)
            {
                values[i] = MathF.Pow(values[i], .65f) * (float)(lane * .42);
                p.LineTo(new Point((i + .5) * spacing, center - values[i]), false, false);
            }
            for (int i = values.Length - 1; i >= 0; --i)
                p.LineTo(new Point((i + .5) * spacing, center + values[i]), false, false);
        }
        path.Freeze();
        dc.DrawGeometry(ink, null, path);
    }
}
