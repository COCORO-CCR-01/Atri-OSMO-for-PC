using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace OsmoWin;

internal sealed class AlbumTransfer(OsmoBus bus, string cameraIp, string bindIp) : IDisposable
{
    private static int _session;

    private TcpClient? _tcp;
    private Process? _helper;

    private async Task ConnectAsync(CancellationToken token)
    {
        if (_tcp != null) return;
        var tcp = new TcpClient(AddressFamily.InterNetwork);
        _tcp = tcp;
        var helper = new Process { StartInfo = new ProcessStartInfo(VideoPipeline.FindUdt())
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true
        }};
        foreach (var arg in new[] { cameraIp, "9001", "0", bindIp }) helper.StartInfo.ArgumentList.Add(arg);
        var port = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        helper.EnableRaisingEvents = true;
        helper.Exited += (_, _) => { port.TrySetException(new IOException("相册接收器已退出。")); ready.TrySetResult(false); };
        helper.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not { } line) return;
            if (line.StartsWith("LISTEN ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(7), out int p) && p is > 0 and <= 65535) port.TrySetResult(p);
            if (line.StartsWith("CONNECTED ", StringComparison.Ordinal)) ready.TrySetResult(true);
            if (line.StartsWith("CONNECT_FAILED", StringComparison.Ordinal)) ready.TrySetResult(false);
        };
        _helper = helper;
        if (!helper.Start()) throw new IOException("无法启动相册接收器。");
        helper.BeginErrorReadLine();
        await tcp.ConnectAsync(IPAddress.Loopback, await port.Task.WaitAsync(TimeSpan.FromSeconds(4), token), token);
        if (!await ready.Task.WaitAsync(TimeSpan.FromSeconds(7), token)) throw new IOException("相册 UDT 9001 握手失败。");
    }

    internal async Task ReceiveAsync(AlbumWire.Entry? entry, Stream output, Action<long>? progress, CancellationToken token)
    {
        await ConnectAsync(token);
        ushort sid = (ushort)Interlocked.Increment(ref _session);
        byte kind = (byte)(entry == null ? 0 : 1);
        void Send(byte[] data)
        {
            if (!bus.Send(1, 0, 0x26, data)) throw new IOException("相册指令发送失败。");
        }
        token.ThrowIfCancellationRequested();
        Send(entry == null ? AlbumWire.ListRequest(sid) : AlbumWire.OriginalRequest(sid, entry.Index));
        try { await ReadAsync(entry, output, progress, _tcp!.GetStream(), kind, sid, Send, token); }
        finally { bus.Send(1, 0, 0x26, AlbumWire.Request(kind, 4, sid, [])); }
    }

    public void Dispose()
    {
        _tcp?.Dispose();
        if (_helper is { } helper)
        {
            try { if (!helper.HasExited) helper.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
            helper.Dispose();
        }
    }

    private static async Task ReadAsync(AlbumWire.Entry? entry, Stream output, Action<long>? progress, NetworkStream stream,
        byte kind, ushort sid, Action<byte[]> send, CancellationToken token)
    {
        var decoder = new AlbumWire.Decoder();
        var buffer = new byte[4096];
        long written = 0, expected = -1;
        uint seq = 0;
        long last = Environment.TickCount64, shown = 0;
        byte tailA = 0, tailB = 0;
        while (true)
        {
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
            idle.CancelAfter(TimeSpan.FromSeconds(8));
            int count;
            try { count = await stream.ReadAsync(buffer, idle.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("等待相册数据超时。"); }
            if (count == 0) throw new EndOfStreamException("相册连接提前结束。");
            foreach (var chunk in decoder.Feed(buffer, count))
            {
                if (chunk.Session != sid || chunk.Kind != kind) continue;
                if (chunk.Type == 4) throw new IOException("机身中止了相册请求。");
                if (chunk.Type != 1 || chunk.Sequence < seq) continue;
                if (chunk.Sequence != seq) throw new InvalidDataException("相册分片不连续，未保存不完整文件。");
                var bytes = chunk.Bytes.AsMemory();
                if (seq++ == 0)
                {
                    if (bytes.Length < (entry == null ? 8 : 16)) throw new InvalidDataException("相册响应头截断。");
                    expected = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Span[4..]);
                    if (entry == null && (expected < 8 || expected > 16 * 1024 * 1024)) throw new InvalidDataException("相册列表长度异常。");
                    if (entry != null)
                    {
                        if (BinaryPrimitives.ReadUInt32LittleEndian(bytes.Span[8..]) != entry.Index || expected != entry.Size + 13L)
                            throw new InvalidDataException("原片编号或长度与列表不一致。");
                        expected -= 13;
                        bytes = bytes[13..];
                        if (!bytes.Span.StartsWith(new byte[] { 0xff, 0xd8, 0xff })) throw new InvalidDataException("未收到 JPEG 原片。");
                    }
                }
                written += bytes.Length;
                if (written > expected) throw new InvalidDataException("相册数据超出声明大小。");
                await output.WriteAsync(bytes, token);
                last = Environment.TickCount64;
                if (entry != null)
                    foreach (byte b in bytes.Span) { tailA = tailB; tailB = b; }
                if (last - shown >= 150) { progress?.Invoke(written); shown = last; }
                if (!chunk.Last) continue;
                if (written != expected || (entry != null && (tailA != 0xff || tailB != 0xd9))) throw new InvalidDataException("相册传输不完整。");
                var ack = new byte[5]; BinaryPrimitives.WriteUInt32LittleEndian(ack, seq);
                send(AlbumWire.Request(kind, 2, sid, ack));
                progress?.Invoke(written);
                return;
            }
            if (Environment.TickCount64 - last > 8000) throw new IOException("未收到匹配的相册数据。");
        }
    }
}
