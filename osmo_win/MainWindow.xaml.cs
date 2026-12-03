using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace OsmoWin;

public partial class MainWindow : Window
{
    private const string CameraIp = "192.168.1.3";
    private const string HandleIp = "192.168.1.2";

    private readonly OsmoBus _bus = new();
    private readonly VideoPipeline _video = new();
    private CameraControl? _ctl;
    private WriteableBitmap? _bmp;
    private string? _localIp;
    private bool _uiPending;
    private int _frameCount;
    private DateTime _fpsAt = DateTime.Now;
    private double _fps;
    private bool _recording;

    private bool _dragging;
    private Point _lastPos;
    private double _dragDist;

    public MainWindow()
    {
        InitializeComponent();
        SetupCombos();
        Loaded += (_, _) => Init();
        Closed += (_, _) => Cleanup();
        _video.FrameReady += OnFrame;
        _bus.Telemetry += OnTelemetry;
    }

    private void SetupCombos()
    {
        ComboIso.ItemsSource = new[] { "100", "200", "400", "800", "1600", "3200" };
        ComboIso.SelectedIndex = 4;
        ComboShutter.ItemsSource = new[]
        {
            "1/2", "1/4", "1/8", "1/15", "1/30", "1/50", "1/60",
            "1/100", "1/125", "1/250", "1/500", "1/1000", "1/2000"
        };
        ComboShutter.SelectedIndex = 7;
        ComboAperture.ItemsSource = new[]
        {
            "1.7", "1.8", "2", "2.2", "2.5", "2.8", "3.2", "3.5", "4", "4.5",
            "5", "5.6", "6.3", "7.1", "8", "9", "10", "11", "13", "14", "16"
        };
        ComboAperture.SelectedIndex = 0;
        ComboWorkMode.ItemsSource = new[] { "拍照", "录像", "回放" };
        ComboWorkMode.SelectedIndex = 1;
        ComboStep.ItemsSource = new[] { "1", "5", "10" };
        ComboStep.SelectedIndex = 1;
    }

    // ---------------------------------------------------------------- init
    private void Init()
    {
        _localIp = FindLocalIp();
        StatusText.Text = _localIp == null
            ? "未找到 192.168.1.x 网卡（先连 OSMO 热点）"
            : $"本机 {_localIp}";

        if (_localIp != null)
        {
            var mac = MacFor(_localIp);
            _ctl = new CameraControl(CameraIp, _localIp);
            if (mac != null) _ctl.SetRemoteMac(mac);
            _ctl.SetBitrate(2_999_999);
            Thread.Sleep(300);
            _ctl.SetBitrate(3_000_000);
            _bus.Connect(HandleIp, 5678, _localIp);
            _video.Start(CameraIp, _localIp);
            Task.Run(KickIdr);
        }

        if (_localIp == null)
        {
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            t.Tick += (_, _) =>
            {
                var ip = FindLocalIp();
                if (ip == null) return;
                t.Stop();
                Init();
            };
            t.Start();
        }
    }

    private void KickIdr()
    {
        // infinite GOP on this encoder: toggle bitrate until an IDR shows up
        for (int i = 0; i < 12 && _video.Frames == 0; i++)
        {
            try
            {
                var probe = Duml.Build(0x02, 0x08, 0x08, 0x11,
                    new byte[] { 0xBF, 0xC6, 0x2D, 0x00 }, 0);
                VideoPipeline.Log($"kick {i} alive={_ctl?.Alive()} frames={_video.Frames} pkt={BitConverter.ToString(probe).Replace("-", "").ToLowerInvariant()}");
                _ctl?.SetBitrate(2_999_999);
                Thread.Sleep(1200);
                _ctl?.SetBitrate(3_000_000);
            }
            catch (Exception ex) { VideoPipeline.Log("kick fail " + ex.Message); }
            Thread.Sleep(800);
        }
        VideoPipeline.Log($"kick done frames={_video.Frames}");
    }

    private static string? FindLocalIp()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var s = ua.Address.ToString();
                if (s.StartsWith("192.168.1.") && s != "192.168.1.1" && s != "192.168.1.2") return s;
            }
        }
        return null;
    }

    private static string? MacFor(string ip)
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.ToString() != ip) continue;
                var b = ni.GetPhysicalAddress().GetAddressBytes();
                if (b.Length == 6) return string.Join(":", b.Select(x => x.ToString("x2")));
            }
        }
        return null;
    }

    // -------------------------------------------------------------- video
    private void OnFrame(byte[] bgra)
    {
        if (_uiPending) return;
        _uiPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            try { Render(bgra); }
            finally { _uiPending = false; }
        }));
    }

    private unsafe void Render(byte[] bgra)
    {
        int w = VideoPipeline.Width, h = VideoPipeline.Height;
        if (_bmp == null)
        {
            _bmp = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
            VideoImage.Source = _bmp;
        }

        // preview auto gain (display only)
        double gain = 1.0;
        double sum = 0;
        int samples = 0;
        fixed (byte* p0 = bgra)
        {
            byte* p = p0;
            for (int i = 0; i < w * h; i += 64)
            {
                int o = i * 4;
                sum += 0.114 * p[o] + 0.587 * p[o + 1] + 0.299 * p[o + 2];
                samples++;
            }
            double mean = samples > 0 ? sum / samples : 0;
            if (ChkAutoGain.IsChecked == true && mean > 1)
                gain = Math.Clamp(100.0 / mean, 1.0, 6.0);
            TxtLuma.Text = $"亮度: {mean:F1}   增益 x{gain:F1}";

            if (gain > 1.01)
            {
                for (int i = 0; i < w * h; i++)
                {
                    int o = i * 4;
                    int b = (int)(p[o] * gain); if (b > 255) b = 255; p[o] = (byte)b;
                    int g = (int)(p[o + 1] * gain); if (g > 255) g = 255; p[o + 1] = (byte)g;
                    int r = (int)(p[o + 2] * gain); if (r > 255) r = 255; p[o + 2] = (byte)r;
                }
            }
        }

        _bmp.WritePixels(new Int32Rect(0, 0, w, h), bgra, w * 4, 0);

        _frameCount++;
        var now = DateTime.Now;
        if ((now - _fpsAt).TotalSeconds >= 1)
        {
            _fps = _frameCount / (now - _fpsAt).TotalSeconds;
            _frameCount = 0;
            _fpsAt = now;
            FpsText.Text = $"{_fps:F1} fps   1280x720";
        }
    }

    // ----------------------------------------------------------- telemetry
    private void OnTelemetry()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            string state = _bus.Online ? "总线已连接" : "总线断开";
            GimbalText.Text = $"云台: pitch {_bus.Pitch / 10.0:F1}°  yaw {_bus.Yaw / 10.0:F1}°   {state}";
        }));
    }

    // -------------------------------------------------------------- mouse
    private void Video_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        _dragDist = 0;
        _lastPos = e.GetPosition(VideoImage);
        VideoImage.CaptureMouse();
    }

    private void Video_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragging || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(VideoImage);
        double dx = p.X - _lastPos.X;
        double dy = p.Y - _lastPos.Y;
        _lastPos = p;
        _dragDist += Math.Abs(dx) + Math.Abs(dy);
        if (_dragDist < 6) return;

        int dyaw = (int)(dx * 1.8);
        int dpitch = (int)(-dy * 1.8);
        Nudge(dyaw, dpitch);
    }

    private void Video_MouseUp(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        VideoImage.ReleaseMouseCapture();
        if (_dragDist > 6) return;

        var p = e.GetPosition(VideoImage);
        double cw = VideoImage.ActualWidth, ch = VideoImage.ActualHeight;
        if (cw < 2 || ch < 2) return;
        double scale = Math.Min(cw / VideoPipeline.Width, ch / VideoPipeline.Height);
        double w = VideoPipeline.Width * scale, h = VideoPipeline.Height * scale;
        double ox = (cw - w) / 2, oy = (ch - h) / 2;
        double u = (p.X - ox) / w, v = (p.Y - oy) / h;
        if (u < 0 || u > 1 || v < 0 || v > 1) return;
        _bus.SetFocusPoint(u, v);
        StatusText.Text = $"对焦 ({u:F2}, {v:F2})";
    }

    private void Nudge(int dyaw, int dpitch)
    {
        int yaw = _bus.Yaw + dyaw;
        int pitch = Math.Clamp(_bus.Pitch + dpitch, -900, 470);
        _bus.SetGimbal(yaw, 0, pitch);
    }

    // ------------------------------------------------------------ controls
    private int Step => int.Parse(ComboStep.SelectedItem?.ToString() ?? "5") * 10;

    private void GimbalUp(object sender, RoutedEventArgs e) => Nudge(0, Step);
    private void GimbalDown(object sender, RoutedEventArgs e) => Nudge(0, -Step);
    private void GimbalLeft(object sender, RoutedEventArgs e) => Nudge(-Step, 0);
    private void GimbalRight(object sender, RoutedEventArgs e) => Nudge(Step, 0);
    private void GimbalCenter(object sender, RoutedEventArgs e) => _bus.CenterGimbal();

    private void Manual_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _bus == null) return;
        _bus.EnsureManual();
        StatusText.Text = "曝光 -> 统一手动 (M)";
    }

    private void Auto_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _bus == null) return;
        _bus.SetExposureMode(0);
        StatusText.Text = "曝光 -> AUTO";
    }

    private static byte IsoCode(string v) => v switch
    {
        "100" => 3, "200" => 4, "400" => 5, "800" => 6, "1600" => 7, "3200" => 8, _ => 6
    };

    private void Iso_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _bus == null || ComboIso.SelectedItem == null) return;
        var v = ComboIso.SelectedItem.ToString()!;
        _bus.EnsureManual();
        _bus.SetIso(IsoCode(v));
        StatusText.Text = $"ISO {v}";
    }

    private void Shutter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _bus == null || ComboShutter.SelectedItem == null) return;
        var v = ComboShutter.SelectedItem.ToString()!;
        var den = int.Parse(v.Split('/')[1]);
        _bus.EnsureManual();
        _bus.SetShutterRecip(den);
        StatusText.Text = $"快门 1/{den}";
    }

    private void Aperture_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _bus == null || ComboAperture.SelectedItem == null) return;
        var v = ComboAperture.SelectedItem.ToString()!;
        _bus.EnsureManual();
        _bus.SetAperture(double.Parse(v));
        StatusText.Text = $"光圈 f/{v}";
    }

    private void Photo_Click(object sender, RoutedEventArgs e)
    {
        _bus.CapturePhoto();
        StatusText.Text = "拍照命令已发送";
    }

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        _recording = !_recording;
        _bus.SetRecording(_recording);
        BtnRecord.Content = _recording ? "停止录像" : "开始录像";
        StatusText.Text = _recording ? "开始录像" : "停止录像";
    }

    private void WorkMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _bus == null || ComboWorkMode.SelectedItem == null) return;
        int idx = ComboWorkMode.SelectedIndex;
        _bus.SetWorkMode((byte)idx);
        StatusText.Text = $"工作模式 -> {ComboWorkMode.SelectedItem}";
    }

    private void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        _video.Stop();
        _bus.Dispose();
        Init();
    }

    private void Cleanup()
    {
        _video.Stop();
        _bus.Dispose();
    }
}
