using System;
using System.IO;
using System.Buffers.Binary;
using System.Globalization;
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
    private Point? _aimOrigin;
    private readonly DispatcherTimer _aimTimer = new() { Interval = TimeSpan.FromMilliseconds(65) };
    private (double U, double V)? _focusPoint;
    private double _yawTarget;
    private double _pitchTarget;
    private bool _targetInit;
    private double _gainSmoothed = 1.0;

    public MainWindow()
    {
        InitializeComponent();
        SetupCombos();
        SetupMonitor();
        Loaded += (_, _) => Init();
        Closing += (_, e) => { if (_formattingCard) { e.Cancel = true; return; } if (_trail != null) { _trail.Cancel(); e.Cancel = true; } };
        Closed += (_, _) => Cleanup();
        _video.FrameReady += OnFrame;
        _bus.Telemetry += OnTelemetry;
        _aimTimer.Tick += (_, _) => AimTick();
        Deactivated += (_, _) => StopAim();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && _aimOrigin.HasValue) { StopAim(); e.Handled = true; } };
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
        ComboFormat.ItemsSource = new[] { "4K UHD 29.97", "1080p 29.97", "720p 29.97" };
        ComboFormat.SelectedIndex = 1;
        ComboWhiteBalance.ItemsSource = new[] { "自动 (0)", "预设 1" };
        ComboMetering.ItemsSource = new[] { "模式 1", "模式 2" };
        ComboAeLock.ItemsSource = new[] { "关闭", "开启" };
        ComboSharpness.ItemsSource = new byte[] { 1, 2 };
        ComboContrast.ItemsSource = ComboSaturation.ItemsSource = new byte[] { 2, 3 };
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
        var monitor = AnalyzeMonitor(bgra);
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            try { Render(bgra); DisplayMonitor(monitor); }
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
    private int _telemetryPending;
    private void OnTelemetry()
    {
        if (Interlocked.Exchange(ref _telemetryPending, 1) != 0) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _telemetryPending, 0);
            if (_bus.CameraState is { Length: >= 47 } camera)
            {
                double f = BinaryPrimitives.ReadUInt16LittleEndian(camera.AsSpan(38)) / 100.0;
                int iso = BinaryPrimitives.ReadInt32LittleEndian(camera.AsSpan(43));
                int shutter = BinaryPrimitives.ReadUInt16LittleEndian(camera.AsSpan(40));
                string value = $"{shutter & 0x7fff}" + (camera[42] == 0 ? "" : $".{camera[42]}");
                string time = (shutter & 0x8000) != 0 ? $"1/{value}" : $"{value}s";
                TxtExposureActual.Text = $"相机实读  f/{f:0.##}   {time}   ISO {iso}   模式码 {camera[20]}";
                TxtFormatActual.Text = $"相机格式码：{camera[13]} / 帧率码：{camera[14]}";
                string mode = camera[20] switch { 0 => "AUTO", 1 => "P", 2 => "S", 3 => "A", 4 => "M", _ => $"模式 {camera[20]}" };
                HudExposure.Text = $"{mode}    f/{f:0.##}    {time}    ISO {iso}";
                string res = camera[13] switch { 4 => "720p", 10 => "1080p", 16 => "4K UHD", _ => $"格式 {camera[13]}" };
                string fps = camera[14] switch { 3 => "29.97 fps", 14 => "30 fps", _ => $"帧率码 {camera[14]}" };
                string work = _bus.StorageState is { Length: > 4 } capture
                    ? capture[4] switch { 0 => "拍照", 1 => "录像模式", 2 => "回放", _ => $"模式 {capture[4]}" }
                    : "模式未知";
                HudCapture.Text = $"{work}   ·   机内视频 {res} / {fps}";
                if (camera.Length > 56)
                {
                    TxtImageState.Text = $"相机实读：白平衡 {camera[23]} / 色温 {camera[24] * 100} K\n" +
                                         $"测光 {camera[22]} / AE 锁 {camera[56]}\n" +
                                         $"锐度 {camera[27]} / 对比度 {camera[28]} / 饱和度 {camera[29]}";
                }
            }
            if (_bus.StorageState is { Length: >= 4 } storage)
            {
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(storage);
                uint stateCode = (flags >> 10) & 15;
                string card = stateCode switch
                {
                    0 when (flags & 0x200) != 0 => "正常",
                    0 or 1 => "无卡",
                    2 => "卡无效",
                    3 => "写保护",
                    4 => "未格式化",
                    5 => "格式化中",
                    8 => "已满",
                    _ => $"状态码 {stateCode}"
                };
                TxtStorage.Text = $"TF 卡：{card}";
                HudStorage.Text = $"TF  {card}";
            }
            if (!_targetInit && _bus.HasFreshAttitude)
            {
                _yawTarget = _bus.Yaw / 10.0;
                _pitchTarget = _bus.Pitch / 10.0;
                _targetInit = true;
            }
            if (_bus.LensState is { Length: > 0 } lens)
                TxtFocusMode.Text = "机身对焦模式：" + ((lens[0] & 3) switch { 0 => "MF", 1 => "单次 AF", 2 => "连续 AF", 3 => "追踪 AF", _ => "未知" });
            string state = _bus.Online ? "总线已连接" : "总线断开";
            GimbalText.Text = $"云台: pitch {_bus.Pitch / 10.0:F1}°  yaw {_bus.Yaw / 10.0:F1}°   {state}";
        }));
    }

    // -------------------------------------------------------------- mouse
    private Rect VideoBounds()
    {
        var fit = PreviewGeometry.Fit(PreviewSurface.ActualWidth, PreviewSurface.ActualHeight,
                                      VideoPipeline.Width, VideoPipeline.Height);
        return new Rect(fit.X, fit.Y, fit.Width, fit.Height);
    }

    private void Preview_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var rect = VideoBounds();
        VideoImage.Width = rect.Width;
        VideoImage.Height = rect.Height;
        LayoutMonitor();
        if (_focusPoint is { } point) PositionFocusBox(rect, point.U, point.V);
        StopAim();
    }

    private void Preview_AimStart(object sender, MouseButtonEventArgs e)
    {
        var point = e.GetPosition(PreviewSurface);
        if (_trail != null || !_bus.HasFreshAttitude || !_targetInit || !VideoBounds().Contains(point) || !PreviewSurface.CaptureMouse()) return;
        _yawTarget = _bus.Yaw / 10.0;
        _pitchTarget = _bus.Pitch / 10.0;
        _aimCancel = new CancellationTokenSource();
        _aimOrigin = point;
        PreviewSurface.Cursor = Cursors.Cross;
        _aimTimer.Start();
        e.Handled = true;
    }

    private void AimTick()
    {
        if (_aimOrigin is not { } origin || !_bus.HasFreshAttitude || Mouse.RightButton != MouseButtonState.Pressed)
        {
            StopAim();
            return;
        }
        var delta = Mouse.GetPosition(PreviewSurface) - origin;
        double yaw = PreviewGeometry.AimRate(delta.X), pitch = PreviewGeometry.AimRate(-delta.Y);
        if ((yaw == 0 && pitch == 0) || (_aimSend is { IsCompleted: false })) return;
        // Limit target lead so a slow or blocked gimbal cannot build up a large move.
        double currentYaw = _bus.Yaw / 10.0, currentPitch = _bus.Pitch / 10.0;
        _yawTarget = currentYaw + Math.Clamp(PreviewGeometry.WrapYaw(_yawTarget - currentYaw) + yaw * .065, -4, 4);
        _pitchTarget = Math.Clamp(currentPitch + Math.Clamp(_pitchTarget - currentPitch + pitch * .065, -4, 4), -90, 47);
        int y = (int)Math.Round(PreviewGeometry.WrapYaw(_yawTarget) * 10);
        int p = (int)Math.Round(_pitchTarget * 10);
        var gesture = _aimCancel!.Token;
        _aimSend = Task.Run(() => { if (!gesture.IsCancellationRequested) _bus.SetGimbal(y, 0, p); });
    }

    private void Preview_AimEnd(object sender, MouseEventArgs e) => StopAim();

    private void StopAim()
    {
        _aimCancel?.Cancel();
        _aimCancel?.Dispose();
        _aimCancel = null;
        _aimTimer.Stop();
        _aimOrigin = null;
        PreviewSurface.Cursor = Cursors.Arrow;
        if (PreviewSurface.IsMouseCaptured) PreviewSurface.ReleaseMouseCapture();
    }

    private void Preview_Focus(object sender, MouseButtonEventArgs e)
    {
        if (_trail != null || _aimOrigin.HasValue || VideoImage.Source == null) return;
        var rect = VideoBounds();
        var p = e.GetPosition(PreviewSurface);
        if (rect.Width < 2 || rect.Height < 2 || !rect.Contains(p)) return;
        double u = (p.X - rect.X) / rect.Width, v = (p.Y - rect.Y) / rect.Height;
        if (!_bus.SetFocusPoint(u, v))
        {
            StatusText.Text = "未发送对焦点：请检查控制总线";
            return;
        }
        _focusPoint = (u, v);
        ShowFocusBox(rect, u, v);
        StatusText.Text = $"已发送对焦点 ({u:P0}, {v:P0})";
    }

    private void PositionFocusBox(Rect rect, double u, double v)
    {
        Canvas.SetLeft(FocusBox, rect.X + u * rect.Width - FocusBox.Width / 2);
        Canvas.SetTop(FocusBox, rect.Y + v * rect.Height - FocusBox.Height / 2);
    }

    private DispatcherTimer? _focusTimer;

    private void ShowFocusBox(Rect rect, double u, double v)
    {
        PositionFocusBox(rect, u, v);
        FocusBox.Visibility = Visibility.Visible;
        _focusTimer?.Stop();
        _focusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _focusTimer.Tick += (_, _) =>
        {
            _focusTimer!.Stop();
            _focusPoint = null;
            FocusBox.Visibility = Visibility.Collapsed;
        };
        _focusTimer.Start();
    }

    private void SendGimbalTarget()
    {
        // targets are in degrees; the wire format uses 0.1 degree units
        double yaw = PreviewGeometry.WrapYaw(_yawTarget);
        _bus.SetGimbal((int)Math.Round(yaw * 10), 0, (int)Math.Round(_pitchTarget * 10));
    }

    private int Step => int.Parse(ComboStep.SelectedItem?.ToString() ?? "5");

    private void GimbalUp(object sender, RoutedEventArgs e) => NudgeKey(0, Step);
    private void GimbalDown(object sender, RoutedEventArgs e) => NudgeKey(0, -Step);
    private void GimbalLeft(object sender, RoutedEventArgs e) => NudgeKey(-Step, 0);
    private void GimbalRight(object sender, RoutedEventArgs e) => NudgeKey(Step, 0);
    private void GimbalCenter(object sender, RoutedEventArgs e)
    {
        if (_trail != null) return;
        _yawTarget = 0;
        _pitchTarget = 0;
        _bus.CenterGimbal();
    }

    private void NudgeKey(int dyaw, int dpitch)
    {
        if (_trail != null) return;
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
        ChangeExposureMode(4, "手动 M");
    }

    private void Auto_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _bus == null) return;
        _ = EnableContinuousExposureAsync();
    }

    private void ChangeExposureMode(byte code, string label)
    {
        if (_trail != null) return;
        StatusText.Text = _bus.SetExposureMode(code)
            ? $"已请求 {label}；请看相机实读"
            : "未发送曝光模式：请检查控制总线";
    }

    private Task ApplyManualAsync(Func<bool> send, string label) => ApplyManualAsync(
        () => Task.FromResult(send() ? $"已请求 {label}；请看相机实读" : $"发送失败：{label}"),
        text => StatusText.Text = text);

    private async Task ApplyManualAsync(Func<Task<string>> apply, Action<string> report)
    {
        if (_trail != null) { report("请先停止轨迹延时"); return; }
        if (!_bus.Online) { report("控制总线未连接"); return; }
        if (_applyingExposure) return;
        _applyingExposure = true;
        ComboIso.IsEnabled = ComboAperture.IsEnabled = ComboShutter.IsEnabled = false;
        RbManual.IsEnabled = RbAuto.IsEnabled = false;
        try
        {
            if (_bus.CameraState is not { Length: > 20 } state || state[20] != 4)
            {
                if (!_bus.SetExposureMode(4)) { report("未发送手动模式"); return; }
                for (int i = 0; i < 30 && _bus.Online; i++)
                {
                    await Task.Delay(50);
                    if (_bus.CameraState is { Length: > 20 } current && current[20] == 4) break;
                }
                if (_bus.CameraState is not { Length: > 20 } confirmed || confirmed[20] != 4)
                {
                    report("相机未回读 M 档（模式码 4），未写入参数");
                    return;
                }
            }
            report(await apply());
        }
        finally
        {
            ComboIso.IsEnabled = ComboAperture.IsEnabled = ComboShutter.IsEnabled = true;
            RbManual.IsEnabled = RbAuto.IsEnabled = true;
            _applyingExposure = false;
        }
    }

    private bool _applyingExposure;

    private static byte IsoCode(string v) => v switch
    {
        "100" => 3, "200" => 4, "400" => 5, "800" => 6, "1600" => 7, "3200" => 8, _ => 6
    };

    private async void Iso_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _bus == null || ComboIso.SelectedItem == null) return;
        var v = ComboIso.SelectedItem.ToString()!;
        await ApplyManualAsync(() => _bus.SetIso(IsoCode(v)), $"ISO {v}");
    }

    private async void Shutter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _bus == null || ComboShutter.SelectedItem == null) return;
        var v = ComboShutter.SelectedItem.ToString()!;
        var den = int.Parse(v.Split('/')[1]);
        await ApplyManualAsync(() => _bus.SetShutterRecip(den), $"快门 1/{den}");
    }

    private async void ApplyAperture_Click(object sender, RoutedEventArgs e)
    {
        if (ComboAperture.SelectedItem is not string value || _applyingExposure) return;
        double f = double.Parse(value, CultureInfo.InvariantCulture);
        int target = (int)Math.Round(f * 100);
        BtnApplyAperture.IsEnabled = false;
        TxtApertureResult.Text = $"正在应用 f/{value}…";
        try
        {
            await ApplyManualAsync(async () =>
            {
                var before = _bus.CameraState;
                if (!_bus.SetAperture(f)) return "光圈发送失败：请检查控制连接";
                for (int i = 0; i < 40 && _bus.Online; i++)
                {
                    await Task.Delay(75);
                    if (_bus.CameraState is { Length: >= 40 } state && !ReferenceEquals(state, before) &&
                        BinaryPrimitives.ReadUInt16LittleEndian(state.AsSpan(38)) == target)
                        return $"已确认实际光圈 f/{value}";
                }
                var actual = _bus.CameraState is { Length: >= 40 } last
                    ? $"f/{BinaryPrimitives.ReadUInt16LittleEndian(last.AsSpan(38)) / 100.0:0.##}"
                    : "无回读";
                return $"未确认 f/{value}；相机实读 {actual}";
            }, text => TxtApertureResult.Text = text);
        }
        finally { BtnApplyAperture.IsEnabled = true; }
    }

    private void ImageSetting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_trail != null || !IsLoaded || sender is not ComboBox box || box.SelectedIndex < 0) return;
        if (_bus.CameraState is not { Length: > 56 } state || !_bus.Online)
        {
            StatusText.Text = "未发送：请等待相机状态回读";
            box.SelectedIndex = -1;
            return;
        }
        byte index = (byte)box.SelectedIndex;
        bool sent = box.Name switch
        {
            nameof(ComboWhiteBalance) => _bus.SetWhiteBalance(index, state[24]),
            nameof(ComboMetering) => _bus.SetMetering((byte)(index + 1)),
            nameof(ComboAeLock) => _bus.SetAeLock(index != 0),
            nameof(ComboSharpness) when box.SelectedItem is byte v => _bus.SetImageLevel(0x38, v),
            nameof(ComboContrast) when box.SelectedItem is byte v => _bus.SetImageLevel(0x3A, v),
            nameof(ComboSaturation) when box.SelectedItem is byte v => _bus.SetImageLevel(0x3C, v),
            _ => false
        };
        StatusText.Text = sent ? "已发送；请看相机实读" : "图像参数发送失败";
        box.SelectedIndex = -1; // The actual value is shown above; allow retry of the same choice.
    }

    private void Format_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_trail != null || !IsLoaded || _bus == null || ComboFormat.SelectedItem == null) return;
        var v = ComboFormat.SelectedItem.ToString()!;
        byte res = v switch { "4K UHD 29.97" => 16, "1080p 29.97" => 10, _ => 4 };
        StatusText.Text = _bus.SetVideoFormat(res, 3)
            ? $"已请求机内格式 {v}；请看回读（目标码 {res}/3）"
            : "未发送录制格式：等待相机参数回读或检查连接";
    }

    private void Photo_Click(object sender, RoutedEventArgs e)
    {
        if (_trail != null || _formattingCard) return;
        _bus.CapturePhoto();
        StatusText.Text = "拍照命令已发送";
    }

    private void Record_Click(object sender, RoutedEventArgs e)
    {
        if (_trail != null || _formattingCard) return;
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
        if (_trail != null || _formattingCard) return;
        if (!IsLoaded || _bus == null || ComboWorkMode.SelectedItem == null) return;
        _bus.SetWorkMode((byte)ComboWorkMode.SelectedIndex);
        StatusText.Text = $"工作模式 -> {ComboWorkMode.SelectedItem}";
    }

    private void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        if (_trail != null || _formattingCard) return;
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
