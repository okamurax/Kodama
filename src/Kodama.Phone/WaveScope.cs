using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Kodama.Core.Audio;

namespace Kodama.Phone;

/// <summary>
/// 波形メーター。通話の音（<see cref="WaveHistory"/>）を、右から左へ流れる棒で描く。1 本が 20 ミリ秒。
/// 濃い棒が音の大きさ（RMS）、薄い棒が波のいちばん大きいところ（ピーク）。
/// 小さな声も見えるように、高さは振幅でなく dB（-50〜0 dBFS）に合わせる。
/// 画面が描き直すたび（およそ 30 回/秒）に読み直す。
/// </summary>
public sealed class WaveScope : FrameworkElement
{
    /// <summary>これより小さい音は描かない（dBFS）。</summary>
    private const double FloorDb = -50;

    /// <summary>1 本の棒にまとめる、WaveHistory の本数（10 ミリ秒 × 2 = 20 ミリ秒）。</summary>
    private const int PerBar = 2;

    private const double BarWidth = 3;
    private const double BarStep = 4;

    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(33);

    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source), typeof(WaveHistory), typeof(WaveScope),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WaveBrushProperty = DependencyProperty.Register(
        nameof(WaveBrush), typeof(Brush), typeof(WaveScope),
        new FrameworkPropertyMetadata(Brushes.LimeGreen, FrameworkPropertyMetadataOptions.AffectsRender, OnBrushChanged));

    public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
        nameof(Label), typeof(string), typeof(WaveScope),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    private static readonly Brush Back = Frozen(new SolidColorBrush(Color.FromRgb(0x1F, 0x29, 0x33)));
    private static readonly Brush LabelBack = Frozen(new SolidColorBrush(Color.FromArgb(0xC0, 0x1F, 0x29, 0x33)));
    private static readonly Brush LabelBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xC7, 0xD2, 0xDC)));
    private static readonly Pen CenterPen = Frozen(new Pen(Frozen(new SolidColorBrush(Color.FromRgb(0x3E, 0x4C, 0x59))), 1));
    private static readonly Typeface Face = new("Yu Gothic UI");

    private Brush _barBrush = Brushes.LimeGreen;
    private Brush _peakBrush = Faded(Brushes.LimeGreen);
    private DateTime _lastFrame;

    public WaveScope()
    {
        SnapsToDevicePixels = true;
        Loaded += (_, _) => CompositionTarget.Rendering += OnRendering;
        Unloaded += (_, _) => CompositionTarget.Rendering -= OnRendering;
    }

    /// <summary>描く音。null なら平らな線だけ。</summary>
    public WaveHistory? Source
    {
        get => (WaveHistory?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public Brush WaveBrush
    {
        get => (Brush)GetValue(WaveBrushProperty);
        set => SetValue(WaveBrushProperty, value);
    }

    /// <summary>左上に出す名前（「受けている音」など）。右上には、今の大きさ（dB）を出す。</summary>
    public string Label
    {
        get => (string)GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    private static void OnBrushChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var scope = (WaveScope)d;
        scope._barBrush = (Brush)e.NewValue;
        scope._peakBrush = Faded((Brush)e.NewValue);
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        if (now - _lastFrame < FrameInterval || !IsVisible)
        {
            return;
        }
        _lastFrame = now;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 2 || height < 2)
        {
            return;
        }
        dc.DrawRectangle(Back, null, new Rect(0, 0, width, height));
        var mid = Math.Floor(height / 2) + 0.5;
        dc.DrawLine(CenterPen, new Point(0, mid), new Point(width, mid));

        // 1 本の棒は 20 ミリ秒（RTP 1 個ぶん）。棒の幅 3 ピクセルと、すき間 1 ピクセル。
        var bars = Math.Min((int)(width / BarStep), WaveHistory.Capacity / PerBar);
        var peaks = Source?.Snapshot(bars * PerBar) ?? Array.Empty<WavePeak>();
        var half = height / 2 - 1;
        var x0 = width - bars * BarStep;
        var loudestRms = 0.0;
        for (var b = 0; b < peaks.Length / PerBar; b++)
        {
            double sumSquares = 0;
            var peak = 0;
            for (var k = 0; k < PerBar; k++)
            {
                var p = peaks[b * PerBar + k];
                sumSquares += (double)p.Rms * p.Rms;
                peak = Math.Max(peak, p.Peak);
            }
            if (peak == 0)
            {
                continue;
            }
            var rms = Math.Sqrt(sumSquares / PerBar);
            if (b >= peaks.Length / PerBar - 5)
            {
                loudestRms = Math.Max(loudestRms, rms);
            }
            var x = Math.Floor(x0 + b * BarStep);
            // 薄い棒が、波のいちばん大きいところ。濃い棒が、音の大きさ（RMS）。
            var hp = Math.Max(1, Scale(peak) * half);
            var hr = Math.Max(1, Scale(rms) * half);
            dc.DrawRectangle(_peakBrush, null, new Rect(x, mid - hp, BarWidth, hp * 2));
            dc.DrawRectangle(_barBrush, null, new Rect(x, mid - hr, BarWidth, hr * 2));
        }

        // 直近 0.1 秒の音の大きさ。
        var db = loudestRms < 1 ? "無音" : $"{Math.Max(-99, 20 * Math.Log10(loudestRms / 32768.0)):0} dB";
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        DrawLabel(dc, Text(Label, dpi), 6);
        var level = Text(db, dpi);
        DrawLabel(dc, level, width - level.Width - 6);
    }

    /// <summary>文字を、波形に重なっても読めるよう、暗い下地の上に書く。</summary>
    private static void DrawLabel(DrawingContext dc, FormattedText text, double x)
    {
        dc.DrawRoundedRectangle(LabelBack, null, new Rect(x - 4, 2, text.Width + 8, text.Height + 2), 3, 3);
        dc.DrawText(text, new Point(x, 3));
    }

    /// <summary>振幅（0〜32768）を、真ん中からの高さ（0〜1）にする。</summary>
    private static double Scale(double amplitude)
    {
        if (amplitude < 1)
        {
            return 0;
        }
        var db = 20 * Math.Log10(amplitude / 32768.0);
        return Math.Min(1, Math.Max(0, (db - FloorDb) / -FloorDb));
    }

    private static FormattedText Text(string text, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, 11, LabelBrush, dpi);

    /// <summary>同じ色を薄くしたもの。</summary>
    private static Brush Faded(Brush brush)
    {
        var faded = brush.Clone();
        faded.Opacity = 0.35;
        faded.Freeze();
        return faded;
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
