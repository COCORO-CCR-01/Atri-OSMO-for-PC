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

    private async Task<OsmoBus.ShotFile> CaptureTrailIdentityAsync(HashSet<uint> known, CancellationToken token)
    {
        var events = new ConcurrentDictionary<OsmoBus.ShotFile, byte>();
        void FileCreated(OsmoBus.ShotFile file) => events.TryAdd(file, 0);
        _bus.JpegCreated += FileCreated;
        try
        {
            var ack = await Task.Run(() => _bus.CapturePhotoConfirmedAsync(token, finishIssued: true), token);
            if (ack != 0) throw new IOException(ack == null ? "单张拍摄应答超时，不重拍。" : $"相机拒绝拍照：0x{ack:X2}。");
            if (!await WaitCameraAsync(() => !events.IsEmpty, 7500)) throw new IOException("未收到本次 JPEG 的落盘编号，不下载。");
            await Task.Delay(350);
            if (events.Count != 1 || events.Keys.Single() is not { Size: > 0 and <= uint.MaxValue } identity || !known.Add(identity.Index))
                throw new IOException("本次拍照的 JPEG 身份不唯一或与旧片冲突，不加入下载队列。");
            return identity;
        }
        finally { _bus.JpegCreated -= FileCreated; }
    }

    private async Task DownloadTrailQueueAsync(List<OsmoBus.ShotFile> queue, string directory, CancellationToken token)
    {
        await InTrailAlbumAsync(async transfer =>
        {
            var album = await ReadTrailListAsync(transfer, token);
            var jpeg = album.Where(e => e.Type == 0).ToLookup(e => e.Index);
            var verified = new List<AlbumWire.Entry>(queue.Count);
            foreach (var identity in queue)
            {
                var matches = jpeg[identity.Index].Take(2).ToArray();
                if (matches.Length != 1 || matches[0].Size != identity.Size)
                    throw new IOException($"卡内编号 {identity.Index} 缺失、重复或大小不符；没有用其他照片替代。");
                verified.Add(matches[0]);
            }
            for (int i = 0; i < verified.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                TxtTrailStatus.Text = $"下载队列：{i + 1}/{verified.Count} · 机内编号 {verified[i].Index}…";
                string target = Path.Combine(directory, $"frame_{i + 1:D8}.jpg");
                string part = target + ".part";
                bool created = false;
                try
                {
                    await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        created = true;
                        await transfer.ReceiveAsync(verified[i], file, null, token);
                        await file.FlushAsync(token);
                    }
                    token.ThrowIfCancellationRequested();
                    File.Move(part, target);
                    created = false;
                }
                finally { if (created) try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            }
        }, token);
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
        int multiplier = TrailSpeed.SelectedIndex switch { 1 => 5, 2 => 10, 3 => 20, 4 => 50, 5 => 100, _ => 0 };
        double? outputSeconds = null;
        if (multiplier == 0 && !string.IsNullOrWhiteSpace(TrailOutputSeconds.Text))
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
        var queue = new List<OsmoBus.ShotFile>();
        var clock = new Stopwatch();
        using var stopClock = token.Register(clock.Stop);
        double lastShot = -plan.IntervalSeconds;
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
            var known = baseline!.Where(e => e.Type == 0).Select(e => e.Index).ToHashSet();
            long intervals = plan.Count - 1;
            for (long slot = 0; unlimited || slot <= intervals; slot++)
            {
                token.ThrowIfCancellationRequested();
                double due = Math.Max(plan.Due(slot), lastShot + plan.IntervalSeconds);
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
                TxtTrailStatus.Text = $"拍摄第 {queue.Count + 1} 张 · 待下载 {queue.Count} 张…";
                // Once the shutter is sent, finish identifying that shot even if Stop is pressed.
                token.ThrowIfCancellationRequested();
                lastShot = clock.Elapsed.TotalSeconds;
                var identity = await CaptureTrailIdentityAsync(known, token);
                queue.Add(identity);
                await File.AppendAllTextAsync(Path.Combine(directory, "capture-queue.csv"),
                    FormattableString.Invariant($"{queue.Count},{identity.Index},{identity.Size}\n"));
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
        }
        clock.Stop();
        BtnTrailStop.IsEnabled = false;
        try
        {
            if (queue.Count > 0)
            {
                using var drain = new CancellationTokenSource();
                _trailDrain = drain;
                BtnTrailStop.Content = "取消下载 / 合成";
                BtnTrailStop.IsEnabled = true;
                await DownloadTrailQueueAsync(queue, directory, drain.Token);
                if (multiplier != 0)
                {
                    double capturedSeconds = !unlimited && !token.IsCancellationRequested && result == "拍摄完成"
                        ? plan.DurationSeconds : clock.Elapsed.TotalSeconds;
                    outputSeconds = TrailPlan.OutputSeconds(capturedSeconds, multiplier, fps);
                }
                TxtTrailStatus.Text = $"{result}；正在合成 {queue.Count} 张…";
                await Task.Run(() => TrailRender.RenderAsync(directory, queue.Count, fps, outputSeconds, drain.Token), drain.Token);
                result += $"；已合成 {queue.Count} 张：{Path.Combine(directory, "timelapse.mp4")}";
            }
            else result += "；没有已确认的照片。";
        }
        catch (OperationCanceledException) { result += "；下载或合成已取消，卡上原片未改动。"; }
        catch (Exception ex) { result += $"；下载或合成失败：{ex.Message}。原片留在卡上，队列及已下载照片在 {directory}"; }
        finally
        {
            _trailDrain = null;
            BtnTrailStop.IsEnabled = false;
            BtnTrailStop.Content = "停止拍摄";
            if (previewStopped)
            {
                try { if (initial[4] != 0 || _bus.StorageState is not { Length: >= 5 } s || s[4] != 0) await RestoreTrailModeAsync(initial[4]); }
                catch (IOException ex) { result += " " + ex.Message; }
                await Task.Run(() => _video.Start(CameraIp, ip));
                _ = Task.Run(KickIdr);
            }
            TxtTrailStatus.Text = result;
            _trail = null;
            foreach (var tab in tabs) tab.IsEnabled = true;
            BtnTrailStart.IsEnabled = true;
        }
    }
}
