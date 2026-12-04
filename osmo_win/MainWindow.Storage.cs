using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace OsmoWin;

public partial class MainWindow
{
    private async void CardCapacity_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        button.IsEnabled = false;
        TxtCardDetails.Text = "正在读取机身 TF 信息…";
        try
        {
            var raw = await Task.Run(_bus.QueryCardAsync);
            var info = raw == null ? null : CardInfo.Parse(raw);
            TxtCardDetails.Text = info switch
            {
                null => "容量不可用：机身未返回有效的 TF 信息。",
                { Inserted: false } => "未插卡。",
                { HasCapacity: true } card => $"机身报告：总容量 {card.Total:N0} MB，剩余 {card.Free:N0} MB（状态 {card.State}）",
                { State: 2 } => "卡已插入，但机身判为无效（2）；总容量 / 剩余容量不可用。",
                { } card => $"容量不可用（机身状态 {card.State}）。"
            };
        }
        finally { button.IsEnabled = true; }
    }

    private async void CameraFtp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        button.IsEnabled = false;
        TxtCameraFtp.Text = "正在检查相机 FTP 的 DCIM 目录…";
        try
        {
            var start = new ProcessStartInfo("curl.exe")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string arg in new[] { "-q", "--noproxy", "*", "-sS", "--connect-timeout", "2", "--max-time", "5" })
                start.ArgumentList.Add(arg);
            if (_localIp is { } ip) { start.ArgumentList.Add("--interface"); start.ArgumentList.Add(ip); }
            start.ArgumentList.Add("--list-only");
            start.ArgumentList.Add($"ftp://{CameraIp}/DCIM/");
            using var proc = Process.Start(start) ?? throw new InvalidOperationException("无法启动 curl.exe");
            var output = proc.StandardOutput.ReadToEndAsync();
            var error = proc.StandardError.ReadToEndAsync();
            await proc.WaitForExitAsync();
            await error;
            TxtCameraFtp.Text = proc.ExitCode switch
            {
                0 => $"DCIM 可访问：{(await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length} 项。当前仅检查，不改动文件。",
                9 or 78 => "FTP 未公开 DCIM。不会在系统目录中上传、删除或改名。",
                _ => $"DCIM 查询失败（curl {proc.ExitCode}）；请检查相机网络。"
            };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        { TxtCameraFtp.Text = $"FTP 检查不可用：{ex.Message}"; }
        finally { button.IsEnabled = true; }
    }
}
