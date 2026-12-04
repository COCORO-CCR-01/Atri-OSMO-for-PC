using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace OsmoWin;

public partial class MainWindow
{
    private CancellationTokenSource? _albumRun;
    private bool CanUseAlbum() => _localIp != null && _bus.Online && !_recording && _trail == null &&
        !_applyingExposure && !_formattingCard && !_settingFocus && !_aimOrigin.HasValue &&
        _aimSend is not { IsCompleted: false } && _bus.StorageState is { Length: >= 5 } state &&
        (state[1] & 0x3e) == 2 && state[4] <= 1 && (state[0] & 0xf8) == 0;

    private void AlbumFiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AlbumDownloadButton.IsEnabled = _albumRun == null && AlbumFiles.SelectedItem is AlbumWire.Entry { Type: 0, Size: > 0 };
    }

    private void AlbumCancel_Click(object sender, RoutedEventArgs e) => _albumRun?.Cancel();

    private async void AlbumList_Click(object sender, RoutedEventArgs e)
    {
        await RunAlbumAsync(async (transfer, token) =>
        {
            using var data = new MemoryStream();
            await transfer.ReceiveAsync(null, data, null, token);
            var entries = AlbumWire.ParseList(data.ToArray());
            AlbumFiles.ItemsSource = entries;
            TxtAlbum.Text = $"{entries.Count} 条机内记录；目前可下载有大小的 JPEG 原片。";
        });
    }

    private async void AlbumDownload_Click(object sender, RoutedEventArgs e)
    {
        if (_albumRun != null || AlbumFiles.SelectedItem is not AlbumWire.Entry { Type: 0, Size: > 0 } entry) return;
        var dialog = new SaveFileDialog { FileName = $"Osmo_{entry.Index}.jpg", Filter = "JPEG 图片|*.jpg", AddExtension = true, OverwritePrompt = false };
        if (dialog.ShowDialog(this) != true) return;
        if (File.Exists(dialog.FileName)) { TxtAlbum.Text = "目标已存在，请选择新文件名。"; return; }
        await RunAlbumAsync(async (transfer, token) =>
        {
            string part = dialog.FileName + "." + Guid.NewGuid().ToString("N") + ".part";
            bool created = false;
            try
            {
                await using (var stream = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    created = true;
                    var progress = new Progress<long>(n => { if (!token.IsCancellationRequested && _albumRun != null) TxtAlbum.Text = $"正在下载 {n:N0} / {entry.Size:N0} 字节…"; });
                    await Task.Run(() => transfer.ReceiveAsync(entry, stream, n => ((IProgress<long>)progress).Report(n), token), token);
                    await stream.FlushAsync(token);
                }
                token.ThrowIfCancellationRequested();
                File.Move(part, dialog.FileName);
                created = false;
                TxtAlbum.Text = $"已保存 {entry.Size:N0} 字节：{Path.GetFileName(dialog.FileName)}";
            }
            finally { if (created) try { File.Delete(part); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        });
    }

    private async Task RunAlbumAsync(Func<AlbumTransfer, CancellationToken, Task> work)
    {
        if (_albumRun != null || !CanUseAlbum()) { TxtAlbum.Text = "需要相机空闲、存储卡正常。"; return; }
        string ip = _localIp!;
        byte original = _bus.StorageState![4];
        using var run = new CancellationTokenSource();
        run.CancelAfter(TimeSpan.FromMinutes(3));
        _albumRun = run;
        AlbumListButton.IsEnabled = AlbumDownloadButton.IsEnabled = AlbumFiles.IsEnabled = false;
        AlbumCancelButton.IsEnabled = true;
        var otherTabs = new System.Collections.Generic.List<TabItem>();
        foreach (var item in Tabs.Items)
            if (item is TabItem { IsSelected: false, IsEnabled: true } tab) { tab.IsEnabled = false; otherTabs.Add(tab); }
        bool requested = false;
        try
        {
            TxtAlbum.Text = "正在打开机内相册…";
            _video.Stop();
            requested = true;
            if (!await Task.Run(() => _bus.SetWorkMode(7), run.Token)) throw new IOException("无法请求相机进入回放。");
            await Task.Delay(500, run.Token);
            using var transfer = new AlbumTransfer(_bus, CameraIp, ip);
            await work(transfer, run.Token);
        }
        catch (OperationCanceledException) { TxtAlbum.Text = "操作已取消或超时，未保留不完整文件。"; }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or System.Net.Sockets.SocketException or System.ComponentModel.Win32Exception)
        { TxtAlbum.Text = $"相册操作失败：{ex.Message}"; }
        finally
        {
            if (requested)
            {
                var prior = _bus.StorageState;
                if (!await Task.Run(() => _bus.SetWorkMode(original)) ||
                    !await WaitCameraAsync(() => _bus.StorageState is { Length: >= 5 } s && s != prior && s[4] == original, 3200))
                    TxtAlbum.Text += " 原拍摄模式未确认恢复，请重连检查。";
                await Task.Run(() => _video.Start(CameraIp, ip));
                _ = Task.Run(KickIdr);
            }
            _albumRun = null;
            foreach (var tab in otherTabs) tab.IsEnabled = true;
            AlbumListButton.IsEnabled = AlbumFiles.IsEnabled = true;
            AlbumCancelButton.IsEnabled = false;
            AlbumDownloadButton.IsEnabled = AlbumFiles.SelectedItem is AlbumWire.Entry { Type: 0, Size: > 0 };
        }
    }
}
