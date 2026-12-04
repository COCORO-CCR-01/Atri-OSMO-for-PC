using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace OsmoWin;

public partial class MainWindow
{
    private CancellationTokenSource? _exposureFollow;
    private sealed record MeterSample(double Light, long At);
    private MeterSample? _followSample;
    private static readonly double[] MeterLinear = Enumerable.Range(0, 256)
        .Select(i => Math.Pow(i / 255.0, 2.2)).ToArray();

    private void SetupExposureFollow()
    {
        FollowIsoMin.ItemsSource = FollowIsoMax.ItemsSource = ExposureFollowPlan.IsoValues;
        FollowSlow.ItemsSource = FollowFast.ItemsSource = ExposureFollowPlan.ShutterValues;
        var apertures = ExposureFollowPlan.ApertureValues.Select(x => (x / 100.0).ToString("0.##", CultureInfo.InvariantCulture)).ToArray();
        FollowOpen.ItemsSource = FollowClosed.ItemsSource = apertures;
        FollowEv.ItemsSource = new[] { "-2", "-1.3", "-1", "-0.7", "-0.3", "0", "0.3", "0.7", "1", "1.3", "2" };
        FollowIsoMin.SelectedItem = 100; FollowIsoMax.SelectedItem = 800;
        FollowSlow.SelectedItem = 60; FollowFast.SelectedItem = 200;
        FollowOpen.SelectedItem = "1.7"; FollowClosed.SelectedItem = "16";
        FollowEv.SelectedItem = "0";
    }

    private void SampleExposure(byte[] frame)
    {
        if (Volatile.Read(ref _exposureFollow) == null) return;
        long now = Environment.TickCount64;
        if (Volatile.Read(ref _followSample) is { } prev && now - prev.At < 80) return;
        int w = VideoPipeline.Width, h = VideoPipeline.Height;
        double sum = 0, count = 0;
        for (int y = h / 8; y < h * 7 / 8; y += 12)
        for (int x = w / 8; x < w * 7 / 8; x += 12)
        {
            int i = (y * w + x) * 4;
            int luma = (29 * frame[i] + 150 * frame[i + 1] + 77 * frame[i + 2]) >> 8;
            sum += MeterLinear[luma]; count++;
        }
        Volatile.Write(ref _followSample, new MeterSample(sum / count, now));
    }

    private void StopExposureFollow_Click(object sender, RoutedEventArgs e) => _exposureFollow?.Cancel();

    private static double ShutterDenominator(byte[] s)
    {
        ushort raw = BinaryPrimitives.ReadUInt16LittleEndian(s.AsSpan(40));
        int decimalDigits = s[42];
        double value = (raw & 0x7fff) + decimalDigits / (decimalDigits < 10 ? 10.0 : decimalDigits < 100 ? 100.0 : 1000.0);
        return (raw & 0x8000) != 0 ? value : value > 0 ? 1 / value : 0;
    }

    private async void StartExposureFollow_Click(object sender, RoutedEventArgs e)
    {
        if (_exposureFollow != null || _applyingExposure || _trail != null || _formattingCard || !_bus.Online)
        { FollowStatus.Text = "需要相机在线，且没有其他曝光、延时或格式化任务。"; return; }
        ExposureFollowPlan plan;
        double target;
        try
        {
            int Aperture(string f) => (int)Math.Round(double.Parse(f, CultureInfo.InvariantCulture) * 100);
            plan = new((int)FollowIsoMin.SelectedItem, (int)FollowIsoMax.SelectedItem,
                (int)FollowSlow.SelectedItem, (int)FollowFast.SelectedItem,
                Aperture((string)FollowOpen.SelectedItem), Aperture((string)FollowClosed.SelectedItem));
            target = .18 * Math.Pow(2, double.Parse((string)FollowEv.SelectedItem, CultureInfo.InvariantCulture));
        }
        catch (ArgumentException) { FollowStatus.Text = "检查 ISO、快门和光圈两个边界的顺序。"; return; }

        using var run = new CancellationTokenSource();
        Volatile.Write(ref _followSample, null);
        Volatile.Write(ref _exposureFollow, run);
        _applyingExposure = true;
        ToggleExposureFollowControls(true);
        var token = run.Token;
        try
        {
            FollowStatus.Text = "等待 M 档和预览测光…";
            var beforeMode = _bus.CameraState;
            if (beforeMode is not { Length: >= 47 } || beforeMode[20] != 4)
            {
                if (!await Task.Run(() => { token.ThrowIfCancellationRequested(); return _bus.SetExposureMode(4); }, token) ||
                    !await WaitCameraAsync(() => _bus.CameraState is { Length: >= 47 } current && current != beforeMode && current[20] == 4, 1800, token))
                    throw new InvalidOperationException("机身未确认切入 M 档");
            }
            long irisSince = 0, cameraAt = Environment.TickCount64;
            byte[]? lastState = null;
            double smooth = double.NaN;
            int direction = 0;
            await Task.Delay(180, token);
            while (_bus.Online)
            {
                token.ThrowIfCancellationRequested();
                long now = Environment.TickCount64;
                if (_bus.CameraState is not { Length: >= 47 } state || state[20] != 4)
                    throw new InvalidOperationException("相机不再处于 M 档");
                if (lastState != state) { lastState = state; cameraAt = now; }
                if (now - cameraAt > 1800) throw new InvalidOperationException("曝光遥测中断");
                if (Volatile.Read(ref _followSample) is not { } sample || now - sample.At > 1500)
                    throw new InvalidOperationException("未收到新预览帧");
                int iso = BinaryPrimitives.ReadInt32LittleEndian(state.AsSpan(43));
                int aperture = BinaryPrimitives.ReadUInt16LittleEndian(state.AsSpan(38));
                double shutter = ShutterDenominator(state);
                if (iso <= 0 || aperture <= 0 || shutter <= 0) throw new InvalidOperationException("未读到有效曝光参数");
                double measured = Math.Log2(Math.Max(.002, sample.Light));
                smooth = double.IsNaN(smooth) ? measured : smooth + .65 * (measured - smooth);
                double error = Math.Log2(target) - smooth;
                var step = plan.Next(error, iso, shutter, aperture, false, out string status);
                if (status == "ISO、快门到限，等待光圈介入")
                {
                    if (irisSince == 0 || direction != Math.Sign(error)) { irisSince = now; direction = Math.Sign(error); }
                    if (now - irisSince >= 650) step = plan.Next(error, iso, shutter, aperture, true, out status);
                }
                else irisSince = 0;
                FollowStatus.Text = $"{status} · 偏差 {error:+0.0;-0.0;0.0} EV";
                if (step is { } next)
                {
                    bool sent = await Task.Run(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        return next.Axis switch
                        {
                            ExposureAxis.Iso => _bus.SetIso((byte)(3 + Array.IndexOf(ExposureFollowPlan.IsoValues, next.Value))),
                            ExposureAxis.Shutter => _bus.SetShutterRecip(next.Value),
                            _ => _bus.SetAperture(next.Value / 100.0)
                        };
                    }, token);
                    if (!sent || !await WaitCameraAsync(() =>
                    {
                        if (_bus.CameraState is not { Length: >= 47 } read || read == state || read[20] != 4) return false;
                        return next.Axis switch
                        {
                            ExposureAxis.Iso => BinaryPrimitives.ReadInt32LittleEndian(read.AsSpan(43)) == next.Value,
                            ExposureAxis.Shutter => Math.Abs(ShutterDenominator(read) - next.Value) < .01,
                            _ => BinaryPrimitives.ReadUInt16LittleEndian(read.AsSpan(38)) == next.Value
                        };
                    }, next.Axis == ExposureAxis.Aperture ? 3000 : 1900, token))
                        throw new InvalidOperationException($"机身未确认 {next.Axis} 新值，不重发");
                    await Task.Delay(next.Axis == ExposureAxis.Aperture ? 320 : 180, token);
                    smooth = double.NaN;
                    irisSince = 0;
                }
                else await Task.Delay(100, token);
            }
            FollowStatus.Text = "控制总线断开，已停止";
        }
        catch (OperationCanceledException) { FollowStatus.Text = "已停止，保留当前机身曝光"; }
        catch (InvalidOperationException ex) { FollowStatus.Text = $"已停止：{ex.Message}"; }
        finally
        {
            Volatile.Write(ref _exposureFollow, null);
            _applyingExposure = false;
            ToggleExposureFollowControls(false);
        }
    }

    private void ToggleExposureFollowControls(bool running)
    {
        FollowStart.IsEnabled = FollowIsoMin.IsEnabled = FollowIsoMax.IsEnabled = FollowSlow.IsEnabled = FollowFast.IsEnabled =
            FollowOpen.IsEnabled = FollowClosed.IsEnabled = FollowEv.IsEnabled = ComboIso.IsEnabled = ComboShutter.IsEnabled =
            ComboAperture.IsEnabled = BtnApplyAperture.IsEnabled = RbManual.IsEnabled = RbAuto.IsEnabled = !running;
        FollowStop.IsEnabled = running;
        if (running) { RbManual.IsChecked = false; RbAuto.IsChecked = false; }
    }
}
