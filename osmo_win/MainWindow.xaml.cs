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
    private string? _recordFile;
    private System.Diagnostics.Process? _recProc;

    // gimbal drag state (absolute target, not telemetry driven)
    private bool _dragMode;
    private bool _dragging;
    private Point _lastPos;
    private double _dragDist;
    private double _yawTarget;
    private double _pitchTarget;
    private bool _targetInit;
    private double _gainSmoothed = 1.0;

    public MainWindow()
    {
        InitializeComponent();
        SetupCombos();
        Loaded += (_, _) => Init();
        Closed += (_, _) => Cleanup();
        _video.FrameReady += OnFrame;
        _bus.Telemetry += OnTelemetry;
        PreviewKeyDown += OnKeyDown;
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
        ComboFormat.ItemsSource = new[] { "4K 30", "1080p 30", "720p 30" };
        ComboFormat.SelectedIndex = 1;
    }

    // ---------------------------------------------------------------- init
    private void Init()
    {
        _localIp = FindLocalIp();
        if (_localIp == null)
        {
            StatusText.Text = "未找到 192.168.1.x 网卡（先连 OSMO 热点）";
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            t.Tick += (_, _) =>
            {
                var ip = FindLocalIp();
                if (ip == null) return;
                t.Stop();
                Init();
            };
            t.Start();
            return;
        }

        StatusText.Text = $"本机 {_localIp}";
        var mac = MacFor(_localIp);
        _ctl = new CameraControl(CameraIp, _localIp);
        if (mac != null) _ctl.SetRemoteMac(mac);
        _ctl.SetBitrate(2_999_999);
        Thread.Sleep(300);
        _ctl.SetBitrate(3_000_000);
        _bus.Connect(HandleIp, 5678, _localIp);
        _bus.EnsureManual();
        _video.Start(CameraIp, _localIp);
        Task.Run(KickIdr);
        _targetInit = false;
    }

    private void KickIdr()
    {
        for (int i = 0; i < 12 && _video.Frames == 0; i++)
        {
            try
            {
                _ctl?.SetBitrate(2_999_999);
                Thread.Sleep(1200);
                _ctl?.SetBitrate(3_000_000);
            }
            catch { }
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

        double gain = 1.0;
        double mean = 0;
        fixed (byte* p0 = bgra)
        {
            byte* p = p0;
            double sum = 0;
            int samples = 0;
            for (int i = 0; i < w * h; i += 64)
            {
                int o = i * 4;
                sum += 0.114 * p[o] + 0.587 * p[o + 1] + 0.299 * p[o + 2];
                samples++;
            }
            mean = samples > 0 ? sum / samples : 0;

            if (ChkAutoGain.IsChecked == true && mean > 1)
            {
                double want = Math.Clamp(90.0 / mean, 1.0, 8.0);
                _gainSmoothed = _gainSmoothed * 0.85 + want * 0.15;
                if (Math.Abs(_gainSmoothed - 1.0) > 0.05) gain = _gainSmoothed;
            }
            else
            {
                _gainSmoothed = 1.0;
            }

            if (gain > 1.01)
            {
                for (int i = 0; i < w * h; i++)
                {
                    int o = i * 4;
                    int b = (int)(p[o] * gain); p[o] = (byte)(b > 255 ? 255 : b);
                    int g = (int)(p[o + 1] * gain); p[o + 1] = (byte)(g > 255 ? 255 : g);
                    int r = (int)(p[o + 2] * gain); p[o + 2] = (byte)(r > 255 ? 255 : r);
                }
            }
        }

        _bmp.WritePixels(new Int32Rect(0, 0, w, h), bgra, w * 4, 0);
        TxtLuma.Text = $"亮度: {mean:F1}   增益 x{gain:F1}";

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
            if (!_targetInit && _bus.Online)
            {
                _yawTarget = _bus.Yaw / 10.0;
                _pitchTarget = _bus.Pitch / 10.0;
                _targetInit = true;
            }
            string state = _bus.Online ? "总线已连接" : "总线断开";
            GimbalText.Text = $"云台: pitch {_bus.Pitch / 10.0:F1}°  yaw {_bus.Yaw / 10.0:F1}°   {state}";
        }));
    }

    // -------------------------------------------------------------- mouse
    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space) return;
        _dragMode = !_dragMode;
        VideoImage.Cursor = _dragMode ? Cursors.Cross : Cursors.Arrow;
        StatusText.Text = _dragMode ? "云台拖拽模式：按住左键拖动（再按 Space 退出）" : "普通模式：点击画面 = 对焦";
        e.Handled = true;
    }

    private void Video_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_dragMode) return;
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
        if (_dragDist < 3) return;

        if (!_targetInit)
        {
            _yawTarget = _bus.Yaw / 10.0;
            _pitchTarget = _bus.Pitch / 10.0;
            _targetInit = true;
        }
        _yawTarget += dx * 0.6;    // degrees per pixel
        _pitchTarget = Math.Clamp(_pitchTarget - dy * 0.6, -90, 47);
        SendGimbalTarget();
    }

    private void Video_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragMode) { ClickFocus(e); return; }
        _dragging = false;
        VideoImage.ReleaseMouseCapture();
    }

    private void ClickFocus(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(VideoImage);
        double cw = VideoImage.ActualWidth, ch = VideoImage.ActualHeight;
        if (cw < 2 || ch < 2) return;
        double scale = Math.Min(cw / VideoPipeline.Width, ch / VideoPipeline.Height);
        double w = VideoPipeline.Width * scale, h = VideoPipeline.Height * scale;
        double ox = (cw - w) / 2, oy = (ch - h) / 2;
        double u = (p.X - ox) / w, v = (p.Y - oy) / h;
        if (u < 0 || u > 1 || v < 0 || v > 1) return;
        _bus.SetFocusModeAf();
        _bus.SetFocusPoint(u, v);
        _bus.TriggerAf();
        ShowFocusBox(ox + u * w, oy + v * h);
        StatusText.Text = $"对焦 ({u:F2}, {v:F2})";
    }

    private DispatcherTimer? _focusTimer;

    private void ShowFocusBox(double x, double y)
    {
        Canvas.SetLeft(FocusBox, x - 32);
        Canvas.SetTop(FocusBox, y - 32);
        FocusBox.Visibility = Visibility.Visible;
        _focusTimer?.Stop();
        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _focusTimer.Tick += (_, _) =>
        {
            _focusTimer!.Stop();
            FocusBox.Visibility = Visibility.Collapsed;
        };
        _focusTimer.Start();
    }

    private void SendGimbalTarget()
    {
        // targets are in degrees; the wire format uses 0.1 degree units
        double yaw = _yawTarget % 360.0;
        if (yaw > 180) yaw -= 360;
        if (yaw < -180) yaw += 360;
        _bus.SetGimbal((int)Math.Round(yaw * 10), 0, (int)Math.Round(_pitchTarget * 10));
    }

    private int Step => int.Parse(ComboStep.SelectedItem?.ToString() ?? "5");

    private void GimbalUp(object sender, RoutedEventArgs e) => NudgeKey(0, Step);
    private void GimbalDown(object sender, RoutedEventArgs e) => NudgeKey(0, -Step);
    private void GimbalLeft(object sender, RoutedEventArgs e) => NudgeKey(-Step, 0);
    private void GimbalRight(object sender, RoutedEventArgs e) => NudgeKey(Step, 0);
    private void GimbalCenter(object sender, RoutedEventArgs e)
    {
        _yawTarget = 0;
        _pitchTarget = 0;
        _bus.CenterGimbal();
    }

    private void NudgeKey(int dyaw, int dpitch)
    {
        if (!_targetInit)
        {
            _yawTarget = _bus.Yaw / 10.0;
            _pitchTarget = _bus.Pitch / 10.0;
            _targetInit = true;
        }
        _yawTarget += dyaw;
        _pitchTarget = Math.Clamp(_pitchTarget + dpitch, -90, 47);
        SendGimbalTarget();
    }

    // ------------------------------------------------------------ controls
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
        double f = double.Parse(v);
        Task.Run(() =>
        {
            _bus.EnsureManual();
            Thread.Sleep(150);          // let the mode switch land first
            _bus.SetAperture(f);
        });
        StatusText.Text = $"光圈 -> f/{v}";
    }

    private void Format_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _bus == null || ComboFormat.SelectedItem == null) return;
        var v = ComboFormat.SelectedItem.ToString()!;
        (byte res, byte fps) = v switch
        {
            "4K 30" => ((byte)0, (byte)0),
            "1080p 30" => ((byte)1, (byte)0),
            "720p 30" => ((byte)2, (byte)0),
            _ => ((byte)1, (byte)0)
        };
        _bus.SetVideoFormat(res, fps);
        StatusText.Text = $"录制格式 -> {v}（实验性）";
    }

    private void Photo_Click(object sender, RoutedEventArgs e)
    {
        _bus.CapturePhoto();
        StatusText.Text = "拍照命令已发送";
    }

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (!_recording)
        {
            _recordFile = Path.Combine(AppContext.BaseDirectory, $"rec_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");
            _recProc = StartRecord(_recordFile);
            _recording = _recProc != null;
            BtnRecord.Content = _recording ? "停止录像" : "开始录像(失败)";
            StatusText.Text = _recording ? $"录像 -> {Path.GetFileName(_recordFile)}" : "录像启动失败";
            return;
        }

        try { _recProc?.Kill(true); } catch { }
        _recProc = null;
        _recording = false;
        BtnRecord.Content = "开始录像";
        StatusText.Text = $"录像已保存: {Path.GetFileName(_recordFile)}";
    }

    private static System.Diagnostics.Process? StartRecord(string file)
    {
        try
        {
            var ff = VideoPipeline.FindFfmpegPublic();
            var args = $"-hide_banner -loglevel error -fflags nobuffer -f h264 " +
                       $"-i tcp://127.0.0.1:9100 -c copy -y \"{file}\"";
            return System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ff, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            VideoPipeline.Log("record fail " + ex.Message);
            return null;
        }
    }

    private void WorkMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _bus == null || ComboWorkMode.SelectedItem == null) return;
        _bus.SetWorkMode((byte)ComboWorkMode.SelectedIndex);
        StatusText.Text = $"工作模式 -> {ComboWorkMode.SelectedItem}";
    }

    private void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        _video.Stop();
        _bus.Dispose();
        _targetInit = false;
        Init();
    }

    private void Cleanup()
    {
        try { _recProc?.Kill(true); } catch { }
        _video.Stop();
        _bus.Dispose();
    }
}
