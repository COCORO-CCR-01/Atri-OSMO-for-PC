using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace OsmoWin;

public partial class MainWindow
{
    // Immutable snapshot: the decoder thread never reads a WPF control.
    private sealed record MonitorOptions(bool Histogram, bool Zebra, bool Peaking, int Threshold);
    private MonitorOptions _monitor = new(false, false, false, 95);
    private long _monitorSampleAt;
    private const int MaskWidth = VideoPipeline.Width / 4, MaskHeight = VideoPipeline.Height / 4;
    private WriteableBitmap? _monitorBitmap;

    private void SetupMonitor()
    {
        AssistThreshold.ItemsSource = new[] { 70, 80, 90, 95, 98, 100 };
        AssistThreshold.SelectedItem = 95;
        TrailPlan_Changed(this, null!);
    }

    private void MonitorSettings_Changed(object sender, RoutedEventArgs e)
    {
        if (AssistPeaking == null || MonitorMask == null) return;
        var options = new MonitorOptions(AssistHistogram.IsChecked == true, AssistZebra.IsChecked == true,
            AssistPeaking.IsChecked == true, AssistThreshold.SelectedItem is int pc ? pc : 95);
        Volatile.Write(ref _monitor, options);
        MonitorHistogram.Visibility = options.Histogram ? Visibility.Visible : Visibility.Collapsed;
        MonitorMask.Source = null;
        LayoutMonitor();
    }

    private void LayoutMonitor()
    {
        if (MonitorMask == null || AssistFrame == null) return;
        var rect = VideoBounds();
        Canvas.SetLeft(MonitorMask, rect.X); Canvas.SetTop(MonitorMask, rect.Y);
        MonitorMask.Width = rect.Width; MonitorMask.Height = rect.Height;
        var lines = new GeometryGroup();
        if (AssistGrid.IsChecked == true)
        {
            for (int i = 1; i < 3; i++)
            {
                double x = rect.X + rect.Width * i / 3, y = rect.Y + rect.Height * i / 3;
                lines.Children.Add(new LineGeometry(new Point(x, rect.Top), new Point(x, rect.Bottom)));
                lines.Children.Add(new LineGeometry(new Point(rect.Left, y), new Point(rect.Right, y)));
            }
        }
        if (AssistFrame.IsChecked == true && rect.Width > 0)
        {
            double h = Math.Min(rect.Height, rect.Width / 2.35);
            lines.Children.Add(new RectangleGeometry(new Rect(rect.X, rect.Y + (rect.Height - h) / 2, rect.Width, h)));
        }
        MonitorGuides.Data = lines;
    }

    private sealed record MonitorSample(MonitorOptions Options, int[] Bins, byte[]? Pixels, double Highlights);

    private MonitorSample? AnalyzeMonitor(byte[] frame)
    {
        var o = Volatile.Read(ref _monitor);
        long now = Environment.TickCount64;
        if ((!o.Histogram && !o.Zebra && !o.Peaking) || now - _monitorSampleAt < 125) return null;
        _monitorSampleAt = now;
        var bins = new int[32];
        var luma = new byte[MaskWidth * MaskHeight];
        byte[]? pixels = o.Zebra || o.Peaking ? new byte[luma.Length * 4] : null;
        int high = 0, threshold = (o.Threshold * 255 + 99) / 100;
        for (int y = 0; y < MaskHeight; y++)
        for (int x = 0; x < MaskWidth; x++)
        {
            int src = ((y * 4 + 2) * VideoPipeline.Width + x * 4 + 2) * 4;
            int v = (29 * frame[src] + 150 * frame[src + 1] + 77 * frame[src + 2]) >> 8;
            luma[y * MaskWidth + x] = (byte)v;
            bins[v >> 3]++;
            if (v >= threshold) high++;
        }
        if (pixels != null)
        {
            for (int y = 0; y < MaskHeight; y++)
            for (int x = 0; x < MaskWidth; x++)
            {
                int j = y * MaskWidth + x, d = j * 4;
                if (o.Zebra && luma[j] >= threshold)
                {
                    if (((x + y) & 7) < 3)
                    { pixels[d + 1] = 190; pixels[d + 2] = 255; pixels[d + 3] = 200; }
                }
                else if (o.Peaking && x > 0 && x < MaskWidth - 1 && y > 0 && y < MaskHeight - 1 &&
                         Math.Abs(luma[j - 1] - luma[j + 1]) + Math.Abs(luma[j - MaskWidth] - luma[j + MaskWidth]) > 74)
                { pixels[d] = 80; pixels[d + 1] = 255; pixels[d + 3] = 170; }
            }
        }
        return new MonitorSample(o, bins, pixels, high / (double)luma.Length);
    }

    private void DisplayMonitor(MonitorSample? sample)
    {
        if (sample == null || !ReferenceEquals(sample.Options, Volatile.Read(ref _monitor))) return;
        if (sample.Pixels is { } pixels)
        {
            _monitorBitmap ??= new WriteableBitmap(MaskWidth, MaskHeight, 96, 96, PixelFormats.Bgra32, null);
            _monitorBitmap.WritePixels(new Int32Rect(0, 0, MaskWidth, MaskHeight), pixels, MaskWidth * 4, 0);
            MonitorMask.Source = _monitorBitmap;
        }
        if (!sample.Options.Histogram) return;
        int max = 1;
        foreach (int n in sample.Bins) max = Math.Max(max, n);
        var points = new PointCollection(32);
        for (int i = 0; i < 32; i++) points.Add(new Point(i * 150.0 / 31, 46 - 44 * sample.Bins[i] / (double)max));
        MonitorHistogramLine.Points = points;
        MonitorLevels.Text = $"≥{sample.Options.Threshold}%：{sample.Highlights:P1}";
    }
}
