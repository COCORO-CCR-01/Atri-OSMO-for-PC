using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace OsmoWin;

public partial class MainWindow
{
    private bool _formattingCard;

    private bool CanFormatCard() => _albumRun == null && _bus.Online && !_recording && _trail == null &&
        _bus.StorageState is { Length: >= 5 } s && s[4] <= 1 && (s[0] & 0xf8) == 0 &&
        (s[1] & 2) != 0 && ((s[1] >> 2) & 15) is 0 or 2 or 4 or 8;

    private async void FormatCard_Click(object sender, RoutedEventArgs e)
    {
        if (_formattingCard || sender is not Button button) return;
        if (!CanFormatCard()) { TxtFormatCard.Text = "需要已插卡且相机处于空闲拍照或录像模式。"; return; }
        if (MessageBox.Show(this, "这会清空 Osmo 内的 microSD 卡。确定格式化？", "格式化存储卡",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        if (!CanFormatCard()) { TxtFormatCard.Text = "卡或相机状态已改变，未发送。"; return; }
        _formattingCard = true;
        button.IsEnabled = false;
        TxtCardDetails.Text = "";
        TxtFormatCard.Text = "已请求格式化，等待机身状态；请勿拔卡或断电。";
        try
        {
            var before = await Task.Run(_bus.QueryCardAsync);
            if (!CanFormatCard() || before == null || CardInfo.Parse(before) is not { Inserted: true, State: 0 or 2 or 4 or 8 })
            { TxtFormatCard.Text = "未能确认卡仍在且可格式化，未发送。"; return; }
            var request = Task.Run(_bus.FormatMicroSdAsync);
            bool observedFormatting = false;
            bool accepted = false;
            long deadline = Environment.TickCount64 + 45000;
            while (_bus.Online && Environment.TickCount64 < deadline)
            {
                await Task.Delay(250);
                if (_bus.StorageState is { Length: >= 4 } push && ((push[1] >> 2) & 15) == 5)
                {
                    observedFormatting = true;
                    TxtFormatCard.Text = "机身正在格式化；请勿拔卡或断电。";
                }
                if (!request.IsCompleted) continue;
                var ack = await request;
                if (ack is { Length: > 0 } && ack[0] != 0)
                { TxtFormatCard.Text = $"机身拒绝格式化（0x{ack[0]:X2}）。"; return; }
                accepted = ack is { Length: > 0 };
                var reply = await Task.Run(_bus.QueryCardAsync);
                if (reply == null || CardInfo.Parse(reply) is not { } card) continue;
                if (card.State == 5) { observedFormatting = true; continue; }
                if (!observedFormatting && !accepted) break;
                if (card.State is 7 or 12) continue;
                if (card.State == 0 && card.HasCapacity)
                {
                    TxtFormatCard.Text = $"格式化完成：总容量 {card.Total:N0} MB，剩余 {card.Free:N0} MB。";
                    return;
                }
                TxtFormatCard.Text = !card.Inserted ? "卡已移除，未确认格式化完成。" :
                    card.State == 2 ? "格式化后机身仍判卡无效（2），未恢复可用。" :
                    $"未确认卡可用（状态 {card.State}，请刷新容量）。";
                return;
            }
            TxtFormatCard.Text = "未确认格式化完成；不会重试。请查看 TF 状态，格式化中勿拔卡或断电。";
        }
        finally { button.IsEnabled = true; _formattingCard = false; }
    }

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

    private async void DcfIndex_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _formattingCard) return;
        button.IsEnabled = false;
        TxtDcfIndex.Text = "正在查询机内文件索引…";
        try
        {
            var raw = await Task.Run(_bus.QueryDcfIndexAsync);
            TxtDcfIndex.Text = raw switch
            {
                { Length: >= 7 } bytes when bytes[0] == 0 =>
                    $"机身 DCF：当前目录编号 {System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(3))}；" +
                    $"目录/文件编号上限 {System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(1))}/" +
                    $"{System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(5))}。这是编号信息，不是文件列表。",
                { Length: > 0 } bytes when bytes[0] != 0 => $"机身拒绝索引查询（0x{bytes[0]:X2}）。",
                _ => "机身未返回有效的 DCF 索引。"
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
