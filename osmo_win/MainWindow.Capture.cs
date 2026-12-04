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
    private bool _aimMoving;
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

    private CancellationTokenSource? _trailDrain;
    private void StopTrail_Click(object sender, RoutedEventArgs e) => (_trailDrain ?? _trail)?.Cancel();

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
            ? $"每程最多 {plan.Count} 张 · 计划间距 {plan.IntervalSeconds:0.##} 秒"
            : "时长至少 1 分钟；间隔至少 3 秒，且不超过时长。";
    }

}
