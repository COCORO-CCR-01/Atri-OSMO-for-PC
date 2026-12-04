using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace OsmoWin;

public partial class MainWindow
{
    private async Task InTrailAlbumAsync(Func<AlbumTransfer, Task> work, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            if (!await Task.Run(() => _bus.SetWorkMode(7), token)) throw new IOException("无法进入相册模式。");
            await Task.Delay(500, token);
            using var transfer = new AlbumTransfer(_bus, CameraIp, _localIp!);
            await work(transfer);
        }
        finally { await RestoreTrailModeAsync(0); }
    }

    private async Task RestoreTrailModeAsync(byte mode)
    {
        var prior = _bus.StorageState;
        if (!await Task.Run(() => _bus.SetWorkMode(mode)) ||
            !await WaitCameraAsync(() => _bus.StorageState is { Length: >= 5 } s && s != prior && s[4] == mode, 3500))
            throw new IOException("相机未确认恢复拍摄模式。");
    }

    private static async Task<List<AlbumWire.Entry>> ReadTrailListAsync(AlbumTransfer transfer, CancellationToken token)
    {
        using var data = new MemoryStream();
        await transfer.ReceiveAsync(null, data, null, token);
        return AlbumWire.ParseList(data.ToArray());
    }

    private async Task<List<AlbumWire.Entry>> ShootAndSaveAsync(List<AlbumWire.Entry> previous, string directory, long number, CancellationToken token)
    {
        var events = new ConcurrentDictionary<OsmoBus.ShotFile, byte>();
        void FileCreated(OsmoBus.ShotFile file) => events.TryAdd(file, 0);
        _bus.JpegCreated += FileCreated;
        try
        {
            var ack = await Task.Run(() => _bus.CapturePhotoConfirmedAsync(token), token);
            if (ack != 0) throw new IOException(ack == null ? "单张拍摄应答超时，不重拍。" : $"相机拒绝拍照：0x{ack:X2}。");
            if (!await WaitCameraAsync(() => !events.IsEmpty, 7500, token)) throw new IOException("未收到本次 JPEG 的落盘编号，不下载。");
            await Task.Delay(350, token);
            var known = previous.Where(x => x.Type == 0).Select(x => x.Index).ToHashSet();
            if (events.Count != 1 || events.Keys.Single() is not { Size: > 0 } identity || known.Contains(identity.Index))
                throw new IOException("本次拍照的 JPEG 身份不唯一或与旧片冲突，不下载。");
            List<AlbumWire.Entry>? updated = null;
            await InTrailAlbumAsync(async transfer =>
            {
                updated = await ReadTrailListAsync(transfer, token);
                var fresh = updated.Where(e => e.Type == 0 && !known.Contains(e.Index)).ToArray();
                if (events.Count != 1 || fresh.Length != 1 || fresh[0].Index != identity.Index || fresh[0].Size != identity.Size)
                    throw new IOException("相册新增 JPEG 与落盘编号或大小不一致，不下载。");
                string target = Path.Combine(directory, $"frame_{number:D8}.jpg");
                string part = target + ".part";
                bool created = false;
                try
                {
                    await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        created = true;
                        await transfer.ReceiveAsync(fresh[0], file, null, token);
                        await file.FlushAsync(token);
                    }
                    token.ThrowIfCancellationRequested();
                    if (events.Count != 1) throw new IOException("下载期间出现另一个 JPEG 身份，未纳入延时。");
                    File.Move(part, target);
                    created = false;
                }
                finally { if (created) try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            }, token);
            return updated!;
        }
        finally { _bus.JpegCreated -= FileCreated; }
    }

    private async void StartTrail_Click(object sender, RoutedEventArgs e)
    {
        if (_trail != null || _albumRun != null || _formattingCard) return;
        bool stationary = TrailStationary.IsChecked == true, unlimited = TrailUnlimited.IsChecked == true;
        bool countdown = TrailCountdown.IsChecked == true;
        if (!CardReady() || _localIp == null || _recording || _applyingExposure || _settingFocus ||
            (!stationary && (_trailStart == null || !_bus.HasFreshAttitude)) ||
            _bus.StorageState is not { Length: >= 5 } initial || initial[4] > 1 || (initial[0] & 0xf8) != 0)
        { TxtTrailStatus.Text = "需空闲相机、正常 TF 卡；移动模式还需要起点和云台遥测。"; return; }
        if (!TryTrailPlan(out var plan)) { TxtTrailStatus.Text = "请检查拍摄时长和间隔。"; return; }
        double? outputSeconds = null;
        if (!string.IsNullOrWhiteSpace(TrailOutputSeconds.Text))
        {
            if (!double.TryParse(TrailOutputSeconds.Text, out double value) || !double.IsFinite(value) || value <= 0)
            { TxtTrailStatus.Text = "成片时长需要是正数。"; return; }
            outputSeconds = value;
        }
        if (!int.TryParse(TrailOutputFps.Text, out int fps) || fps is < 1 or > 120)
        { TxtTrailStatus.Text = "帧率请输入 1–120 的整数。"; return; }
        string ip = _localIp;
        var start = _trailStart.GetValueOrDefault();
        double endYaw = _bus.Yaw / 10.0, endPitch = _bus.Pitch / 10.0;
        if (!stationary && MessageBox.Show(this, "云台会返回起点，并在起终点之间移动。请确保周围无遮挡。", "开始延时", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        if (!CardReady() || _albumRun != null || _formattingCard) return;
        StopAim();
        using var run = new CancellationTokenSource();
        _trail = run;
        var token = run.Token;
        BtnTrailStart.IsEnabled = false;
        BtnTrailStop.IsEnabled = true;
        var tabs = new List<TabItem>();
        foreach (var item in Tabs.Items)
            if (item is TabItem { IsSelected: false, IsEnabled: true } tab) { tab.IsEnabled = false; tabs.Add(tab); }
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Osmo Timelapse", $"{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}");
        long saved = 0;
        bool moving = false, previewStopped = false;
        string result = "拍摄完成";
        try
        {
            Directory.CreateDirectory(directory);
            if (_aimSend != null) await _aimSend;
            token.ThrowIfCancellationRequested();
            _video.Stop(); previewStopped = true;
            List<AlbumWire.Entry>? baseline = null;
            TxtTrailStatus.Text = "读取拍前文件清单…";
            await InTrailAlbumAsync(async a => baseline = await ReadTrailListAsync(a, token), token);
            var clock = new Stopwatch();
            long intervals = plan.Count - 1;
            for (long slot = 0; unlimited || slot <= intervals; slot++)
            {
                token.ThrowIfCancellationRequested();
                if (slot > 0)
                {
                    // Never catch up in a burst; resume at the first future slot.
                    slot = Math.Max(slot, (long)Math.Ceiling(clock.Elapsed.TotalSeconds / plan.IntervalSeconds));
                    if (!unlimited && slot > intervals) break;
                }
                double due = slot * plan.IntervalSeconds;
                if (!CardReady() || _bus.StorageState![4] != 0) throw new IOException("卡或拍照模式不可用。");
                if (!stationary)
                {
                    double t = plan.Position(slot);
                    double yaw = start.Yaw + (endYaw - start.Yaw) * t, pitch = start.Pitch + (endPitch - start.Pitch) * t;
                    if (!_bus.HasFreshAttitude) throw new IOException("云台遥测中断。");
                    moving = true;
                    if (!await Task.Run(() => _bus.SetGimbal((int)Math.Round(yaw * 10), 0, (int)Math.Round(pitch * 10)), token))
                        throw new IOException("云台命令发送失败。");
                    long stable = 0;
                    if (!await WaitCameraAsync(() =>
                    {
                        if (!_bus.HasFreshAttitude) throw new IOException("云台遥测中断。");
                        if (Math.Abs(_bus.Yaw / 10.0 - yaw) > 1.5 || Math.Abs(_bus.Pitch / 10.0 - pitch) > 1.5) { stable = 0; return false; }
                        if (stable == 0) stable = Environment.TickCount64;
                        return Environment.TickCount64 - stable >= 350;
                    }, 12000, token)) throw new IOException("云台未到位，未拍照。");
                    moving = false;
                }
                if (slot == 0 && countdown)
                    for (int i = 3; i > 0; i--) { TxtTrailStatus.Text = $"{i} 秒后开拍…"; await Task.Delay(1000, token); }
                while (due - clock.Elapsed.TotalSeconds is > .002 and var remaining)
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, remaining)), token);
                if (slot == 0) clock.Start();
                if (slot > 0 && clock.Elapsed.TotalSeconds > due + 1) continue;
                TxtTrailStatus.Text = $"拍摄并核对第 {saved + 1} 张，已保存 {saved} 张…";
                baseline = await ShootAndSaveAsync(baseline!, directory, saved + 1, token);
                saved++;
            }
        }
        catch (OperationCanceledException) { result = "已停止拍摄"; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or UnauthorizedAccessException or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception)
        { result = $"拍摄结束：{ex.Message}"; }
        finally
        {
            if (moving && _bus.HasFreshAttitude)
            {
                await Task.Run(() =>
                {
                    _bus.SetGimbalSpeed(0, 0);
                    _bus.SetGimbal(_bus.Yaw, _bus.Roll, _bus.Pitch);
                });
            }
            if (previewStopped)
            {
                try { if (initial[4] != 0 || _bus.StorageState is not { Length: >= 5 } s || s[4] != 0) await RestoreTrailModeAsync(initial[4]); }
                catch (IOException ex) { result += " " + ex.Message; }
                await Task.Run(() => _video.Start(CameraIp, ip));
                _ = Task.Run(KickIdr);
            }
        }
        // The interrupted frame may have completed its rename before a mode restore failed.
        if (File.Exists(Path.Combine(directory, $"frame_{saved + 1:D8}.jpg"))) saved++;
        BtnTrailStop.IsEnabled = false;
        try
        {
            if (saved > 0)
            {
                TxtTrailStatus.Text = $"{result}；正在合成 {saved} 张…";
                await TrailRender.RenderAsync(directory, saved, fps, outputSeconds, CancellationToken.None);
                result += $"；已合成 {saved} 张：{Path.Combine(directory, "timelapse.mp4")}";
            }
            else result += "；没有已校验的照片可合成。";
        }
        catch (Exception ex) { result += $"；合成失败：{ex.Message}。原片保留在 {directory}"; }
        finally
        {
            TxtTrailStatus.Text = result;
            _trail = null;
            foreach (var tab in tabs) tab.IsEnabled = true;
            BtnTrailStart.IsEnabled = true;
        }
    }
}
