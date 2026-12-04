using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace OsmoWin;

public partial class MainWindow
{
    private CancellationTokenSource? _aimCancel;
    private Task? _aimSend;
    private CancellationTokenSource? _trail;
    private (double Yaw, double Pitch)? _trailStart;

    private async Task<bool> WaitCameraAsync(Func<bool> condition, int milliseconds, CancellationToken token = default)
    {
        long end = Environment.TickCount64 + milliseconds;
        while (_bus.Online && Environment.TickCount64 < end)
        {
            token.ThrowIfCancellationRequested();
            if (condition()) return true;
            await Task.Delay(75, token);
        }
        return false;
    }

    private async Task EnableContinuousExposureAsync()
    {
        if (_trail != null || _applyingExposure) return;
        _applyingExposure = true;
        RbAuto.IsEnabled = RbManual.IsEnabled = false;
        try
        {
            var old = _bus.CameraState;
            if (await Task.Run(() => _bus.SetExposureMode(1)) &&
                await WaitCameraAsync(() => _bus.CameraState is { Length: > 20 } s && s != old && s[20] == 1, 1800))
            {
                old = _bus.CameraState;
                if (await Task.Run(() => _bus.SetAeLock(false)) &&
                    await WaitCameraAsync(() => _bus.CameraState is { Length: > 56 } s && s != old && s[20] == 1 && s[56] == 0, 1800))
                {
                    StatusText.Text = "已确认 P 档，AE 未锁定";
                    return;
                }
            }
            RbAuto.IsChecked = false;
            StatusText.Text = "未确认 P 档连续曝光；请检查相机回读";
        }
        finally { _applyingExposure = false; RbAuto.IsEnabled = RbManual.IsEnabled = true; }
    }

    private async void ContinuousFocus_Click(object sender, RoutedEventArgs e) => await ApplyFocusModeAsync(2, "连续 AF");
    private async void SingleFocus_Click(object sender, RoutedEventArgs e) => await ApplyFocusModeAsync(1, "单次 AF");

    private bool _settingFocus;
    private async Task ApplyFocusModeAsync(byte mode, string label)
    {
        if (_trail != null || _settingFocus) return;
        _settingFocus = true;
        try
        {
            var old = _bus.LensState;
            bool sent = await Task.Run(() => _bus.SetFocusMode(mode));
            bool ok = sent && await WaitCameraAsync(() => _bus.LensState is { Length: > 0 } lens && lens != old && (lens[0] & 3) == mode, 1800);
            StatusText.Text = ok ? $"机身已回读 {label}" : $"未确认 {label}";
        }
        finally { _settingFocus = false; }
    }

    private void SaveTrailStart_Click(object sender, RoutedEventArgs e)
    {
        if (_trail != null || !_bus.HasFreshAttitude) { TxtTrailStatus.Text = "等待云台姿态，或先结束当前任务"; return; }
        _trailStart = (_bus.Yaw / 10.0, _bus.Pitch / 10.0);
        TxtTrailStart.Text = $"起点：航向 {_trailStart.Value.Yaw:F1}° / 俯仰 {_trailStart.Value.Pitch:F1}°";
    }

    private bool CardReady() => _bus.Online && _bus.StorageState is { Length: >= 5 } data &&
        (BinaryPrimitives.ReadUInt32LittleEndian(data) & 0x3e00) == 0x0200;

    private void StopTrail_Click(object sender, RoutedEventArgs e) => _trail?.Cancel();

    private bool TryTrailPlan(out TrailPlan plan)
    {
        plan = default;
        return int.TryParse(TrailDuration.Text, out int minutes) && int.TryParse(TrailInterval.Text, out int interval) &&
               TrailPlan.TryCreate(minutes, interval, out plan);
    }

    private void TrailPlan_Changed(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (TxtTrailPlan == null || TrailDuration == null || TrailInterval == null) return;
        TxtTrailPlan.Text = TryTrailPlan(out var plan)
            ? $"预计 {plan.Count} 张 · 实际计划间距 {plan.IntervalSeconds:0.##} 秒 · 30 fps 成片约 {plan.Count / 30.0:0.0} 秒"
            : "时长 1–480 分钟；间隔 3–3600 秒，且不超过时长。";
    }

    private async void StartTrail_Click(object sender, RoutedEventArgs e)
    {
        if (_trail != null || _formattingCard) return;
        bool stationary = TrailStationary.IsChecked == true;
        bool countdown = TrailCountdown.IsChecked == true;
        if ((!stationary && (_trailStart == null || !_bus.HasFreshAttitude)) || !CardReady() || _recording || _applyingExposure || _settingFocus)
        {
            TxtTrailStatus.Text = "需要正常 TF 卡且没有其他拍摄任务；轨迹模式还需已记录起点及在线云台。";
            return;
        }
        if (_bus.StorageState is not { Length: >= 5 } initial || initial[4] > 1 || (initial[0] & 0xc0) != 0)
        { TxtTrailStatus.Text = "相机不在空闲取景模式。"; return; }
        if (!TryTrailPlan(out var plan)) { TxtTrailStatus.Text = "请检查时长和间隔。"; return; }
        int count = plan.Count;

        var start = _trailStart.GetValueOrDefault();
        double endYaw = _bus.Yaw / 10.0, endPitch = _bus.Pitch / 10.0;
        if (!stationary && (start.Pitch is < -90 or > 47 || endPitch is < -90 or > 47))
        { TxtTrailStatus.Text = "起终点超出已配置的俯仰范围。"; return; }
        double span = PreviewGeometry.WrapYaw(endYaw - start.Yaw);
        var description = stationary ? "定点拍摄，不移动云台。" : $"云台将返回起点再沿短路径移动，航向 {span:+0.0;-0.0;0}°。请确认周围无遮挡。";
        if (MessageBox.Show(this, $"{description} 时长 {plan.DurationSeconds / 60} 分钟，预计 {count} 张。",
                            "开始轨迹延时", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        StopAim();
        using var run = new CancellationTokenSource();
        _trail = run;
        var token = run.Token;
        BtnTrailStart.IsEnabled = false;
        BtnTrailStop.IsEnabled = true;
        bool changed = initial[4] != 0;
        int accepted = 0;
        try
        {
            if (_aimSend != null) await _aimSend;
            if (changed && (!await Task.Run(() => _bus.SetWorkMode(0), token) ||
                !await WaitCameraAsync(() => _bus.StorageState is { Length: > 4 } mode && mode[4] == 0, 2200, token)))
                throw new InvalidOperationException("相机未确认进入拍照模式");
            var clock = new Stopwatch();
            int skipped = 0;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!CardReady() || (!stationary && !_bus.HasFreshAttitude)) throw new InvalidOperationException("TF 卡或云台状态不可用");
                // Do not bunch delayed shots. Skip expired intermediate slots before moving.
                double due = plan.Due(i);
                if (i > 0 && i < count - 1 && clock.Elapsed.TotalSeconds >= due)
                { skipped++; continue; }
                if (i > 0 && clock.Elapsed.TotalSeconds > plan.DurationSeconds + 1)
                    throw new InvalidOperationException("已超过计划结束时间，不补拍");
                double t = due / plan.DurationSeconds;
                double yaw = PreviewGeometry.WrapYaw(start.Yaw + span * t), pitch = start.Pitch + (endPitch - start.Pitch) * t;
                if (!stationary)
                {
                    TxtTrailStatus.Text = $"移动到第 {i + 1}/{count} 个拍摄点…";
                    if (!await Task.Run(() => _bus.SetGimbal((int)Math.Round(yaw * 10), 0, (int)Math.Round(pitch * 10)), token))
                        throw new InvalidOperationException("云台目标发送失败");
                    long stableAt = -1;
                    if (!await WaitCameraAsync(() =>
                    {
                        if (!_bus.HasFreshAttitude) throw new InvalidOperationException("云台遥测中断");
                        if (Math.Abs(PreviewGeometry.WrapYaw(_bus.Yaw / 10.0 - yaw)) > 1.5 || Math.Abs(_bus.Pitch / 10.0 - pitch) > 1.5)
                        { stableAt = -1; return false; }
                        if (stableAt < 0) stableAt = Environment.TickCount64;
                        return Environment.TickCount64 - stableAt >= 350;
                    }, 12000, token)) throw new InvalidOperationException("云台未到位，不触发拍照");
                }
                if (i == 0 && countdown)
                {
                    for (int seconds = 3; seconds > 0; seconds--)
                    {
                        TxtTrailStatus.Text = $"第一张将在 {seconds} 秒后拍摄…";
                        await Task.Delay(1000, token);
                    }
                }
                if (i > 0 && TimeSpan.FromSeconds(due) - clock.Elapsed is { Ticks: > 0 } wait)
                    await Task.Delay(wait, token);
                if (i > 0 && clock.Elapsed.TotalSeconds > due + 1)
                {
                    if (i == count - 1) throw new InvalidOperationException("结束点错过计划时间，不补拍");
                    skipped++; continue;
                }
                if (!CardReady() || _bus.StorageState![4] != 0 ||
                    (!stationary && (!_bus.HasFreshAttitude || Math.Abs(PreviewGeometry.WrapYaw(_bus.Yaw / 10.0 - yaw)) > 1.5 || Math.Abs(_bus.Pitch / 10.0 - pitch) > 1.5)))
                    throw new InvalidOperationException("拍摄条件改变，不触发拍照");
                if (i == 0) clock.Start();
                var ack = await Task.Run(() => _bus.CapturePhotoConfirmedAsync(token), token);
                if (ack != 0) throw new InvalidOperationException(ack is byte code ? $"拍照被拒绝：0x{code:X2}" : "拍照回包超时，不重试");
                accepted++;
                TxtTrailStatus.Text = $"已确认 {accepted}/{count} 次 · 跳过 {skipped} · {clock.Elapsed.TotalSeconds:0}/{plan.DurationSeconds} 秒";
            }
        }
        catch (OperationCanceledException) { TxtTrailStatus.Text = $"已停止；确认收到 {accepted} 次拍照应答。"; }
        catch (InvalidOperationException ex) { TxtTrailStatus.Text = $"已停止：{ex.Message}（已确认 {accepted}/{count} 次）"; }
        finally
        {
            if (changed && _bus.Online)
            {
                bool restored = await Task.Run(() => _bus.SetWorkMode(initial[4])) &&
                                await WaitCameraAsync(() => _bus.StorageState is { Length: > 4 } s && s[4] == initial[4], 2000);
                if (!restored) TxtTrailStatus.Text += "；原拍摄模式未确认恢复";
            }
            _targetInit = false;
            _trail = null;
            BtnTrailStart.IsEnabled = true;
            BtnTrailStop.IsEnabled = false;
        }
    }
}
