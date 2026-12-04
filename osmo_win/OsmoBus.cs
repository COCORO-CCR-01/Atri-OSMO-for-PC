using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace OsmoWin;

/// <summary>DUML bus client (handle 192.168.1.2:5678).</summary>
public sealed class OsmoBus : IDisposable
{
    public const byte Camera = 0x01;
    public const byte App = 0x02;
    public const byte Gimbal = 0x04;

    private Socket? _sock;
    private Thread? _reader;
    private volatile bool _running;
    private ushort _seq;
    private readonly object _sendGate = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, System.Threading.Tasks.TaskCompletionSource<byte?>> _photoReplies = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(byte Command, ushort Sequence), System.Threading.Tasks.TaskCompletionSource<byte[]?>> _storageReplies = new();
    private long _attitudeAt;
    public bool HasFreshAttitude => Online && Environment.TickCount64 - Interlocked.Read(ref _attitudeAt) < 650;

    public bool Online { get; private set; }
    public int Pitch { get; private set; }
    public int Roll { get; private set; }
    public int Yaw { get; private set; }
    public byte[]? StorageState { get; private set; }
    public byte[]? CameraState { get; private set; }
    public byte[]? LensState { get; private set; }
    internal sealed record ShotFile(uint Index, ulong Size);
    internal event Action<ShotFile>? JpegCreated;
    public event Action? Telemetry;

    public bool Connect(string host, int port, string? sourceIp = null)
    {
        try
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            if (!string.IsNullOrEmpty(sourceIp))
                s.Bind(new IPEndPoint(IPAddress.Parse(sourceIp), 0));
            s.Connect(new IPEndPoint(IPAddress.Parse(host), port));
            s.NoDelay = true;
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            s.SendTimeout = 1000;
            CameraState = StorageState = LensState = null;
            Interlocked.Exchange(ref _attitudeAt, 0);
            _sock = s;
            _running = true;
            Online = true;
            _reader = new Thread(ReadLoop) { IsBackground = true };
            _reader.Start();
            return true;
        }
        catch
        {
            Online = false;
            return false;
        }
    }

    private void ReadLoop()
    {
        var buf = new byte[1 << 16];
        var acc = new List<byte>(1 << 16);
        while (_running && _sock != null)
        {
            int n;
            try { n = _sock.Receive(buf); }
            catch { break; }
            if (n <= 0) break;
            for (int i = 0; i < n; i++) acc.Add(buf[i]);
            while (true)
            {
                int idx = acc.IndexOf(0x55);
                if (idx > 0) acc.RemoveRange(0, idx);
                if (acc.Count < 13) break;
                if (!Duml.TryParse(acc.ToArray(), out var pkt, out int used) || pkt == null) break;
                acc.RemoveRange(0, used);
                Handle(pkt);
            }
        }
        Online = false;
    }

    private void Handle(Duml.Packet p)
    {
        if (p.Src == Camera && p.Dst == App && p.CmdSet == 2 && p.CmdId is (0x71 or 0x72 or 0x98) && (p.Flags & 0x80) != 0)
        {
            if (_storageReplies.TryGetValue((p.CmdId, p.Seq), out var storage)) storage.TrySetResult(p.Data);
            return;
        }
        if (p.Src == Camera && p.Dst == App && p.CmdSet == 2 && p.CmdId == 1 && (p.Flags & 0x80) != 0)
        {
            if (_photoReplies.TryGetValue(p.Seq, out var pending))
                pending.TrySetResult(p.Data.Length > 0 ? p.Data[0] : null);
            return;
        }
        if (p.Src == 0x04 && p.CmdSet == 0x04 && p.CmdId == 0x05 && p.Data.Length >= 6)
        {
            Pitch = BinaryPrimitives.ReadInt16LittleEndian(p.Data.AsSpan(0));
            Roll = BinaryPrimitives.ReadInt16LittleEndian(p.Data.AsSpan(2));
            Yaw = BinaryPrimitives.ReadInt16LittleEndian(p.Data.AsSpan(4));
            Interlocked.Exchange(ref _attitudeAt, Environment.TickCount64);
            Telemetry?.Invoke();
        }
        else if (p.Src == Camera && p.CmdSet == 0x02 && (p.Flags & 0x80) == 0)
        {
            if (p.CmdId == 0x84 && p.Data is { Length: >= 17 } f && f[0] == 0)
                JpegCreated?.Invoke(new(BinaryPrimitives.ReadUInt32LittleEndian(f.AsSpan(1)), BinaryPrimitives.ReadUInt64LittleEndian(f.AsSpan(5))));
            if (p.CmdId == 0x80) StorageState = p.Data;
            else if (p.CmdId == 0x81) CameraState = p.Data;
            else if (p.CmdId == 0x87) LensState = p.Data;
            Telemetry?.Invoke();
        }
    }

    public bool Send(byte dst, byte cmdSet, byte cmdId, byte[]? data = null, byte flags = 0)
    {
        lock (_sendGate)
        {
            var sock = _sock;
            if (sock == null || !Online) return false;
            var pkt = Duml.Build(App, dst, cmdSet, cmdId, data ?? Array.Empty<byte>(), _seq++, flags);
            try
            {
                int offset = 0;
                while (offset < pkt.Length)
                {
                    int sent = sock.Send(pkt.AsSpan(offset));
                    if (sent == 0) return false;
                    offset += sent;
                }
                return true;
            }
            catch (SocketException) { return false; }
            catch (ObjectDisposedException) { return false; }
        }
    }

    // ---- camera -----------------------------------------------------------
    public bool SetExposureMode(byte mode) => Send(Camera, 0x02, 0x1E, new[] { mode, (byte)0 }, 0x40);
    public bool SetIso(byte code) => Send(Camera, 0x02, 0x2A, new[] { code }, 0x40);

    public bool SetAperture(double f)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)Math.Round(f * 100));
        return Send(Camera, 0x02, 0x26, b, 0x40);
    }

    internal static byte[] ShutterPayload(int denominator)
    {
        if (denominator is < 1 or > 0x7fff) throw new ArgumentOutOfRangeException(nameof(denominator));
        byte[] b = [1, 0, 0, 0];
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(1), (ushort)(0x8000 | denominator));
        return b;
    }

    public bool SetShutterRecip(int denominator) => Send(Camera, 0x02, 0x28, ShutterPayload(denominator), 0x40);

    public bool SetFocusPoint(double u, double v)
    {
        var b = new byte[8];
        BitConverter.GetBytes((float)u).CopyTo(b, 0);
        BitConverter.GetBytes((float)v).CopyTo(b, 4);
        return Send(Camera, 0x02, 0x30, b, 0x40);
    }

    public bool SetVideoFormat(byte resolution, byte frameRate)
    {
        // Keep existing lens FOV / secondary-stream values rather than inventing defaults.
        if (CameraState is not { Length: >= 18 } state) return false;
        return Send(Camera, 0x02, 0x18, [resolution, frameRate, state[15], state[16], state[17]], 0x40);
    }

    public System.Threading.Tasks.Task<byte[]?> QueryCardAsync() => CardRequestAsync(0x71, 2);
    public System.Threading.Tasks.Task<byte[]?> QueryDcfIndexAsync() => CardRequestAsync(0x98, 2);
    public System.Threading.Tasks.Task<byte[]?> FormatMicroSdAsync() => CardRequestAsync(0x72, 10);

    private async System.Threading.Tasks.Task<byte[]?> CardRequestAsync(byte command, int timeoutSeconds)
    {
        (byte, ushort) key;
        var pending = new System.Threading.Tasks.TaskCompletionSource<byte[]?>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sendGate)
        {
            key = (command, _seq);
            _storageReplies[key] = pending;
            if (!Send(Camera, 2, command, [0], 0x40)) pending.TrySetResult(null);
        }
        try { return await pending.Task.WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
        finally { _storageReplies.TryRemove(key, out _); }
    }

    public bool SetFocusMode(byte mode) => Send(Camera, 0x02, 0x24, [mode], 0x40);
    public bool SetWorkMode(byte mode) => Send(Camera, 0x02, 0x10, [mode], 0x40);
    public bool CapturePhoto() => Send(Camera, 0x02, 0x01, [1], 0x40);

    public async System.Threading.Tasks.Task<byte?> CapturePhotoConfirmedAsync(CancellationToken token, bool finishIssued = false)
    {
        ushort sequence;
        var pending = new System.Threading.Tasks.TaskCompletionSource<byte?>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_sendGate)
        {
            token.ThrowIfCancellationRequested();
            sequence = _seq;
            _photoReplies[sequence] = pending;
            if (!CapturePhoto()) pending.TrySetResult(null);
        }
        try { return await pending.Task.WaitAsync(TimeSpan.FromSeconds(3), finishIssued ? CancellationToken.None : token).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
        finally { _photoReplies.TryRemove(sequence, out _); }
    }
    public void SetRecording(bool on) => Send(Camera, 0x02, 0x02, new[] { (byte)(on ? 1 : 0) });
    public bool SetWhiteBalance(byte preset, byte temperature) => Send(Camera, 0x02, 0x2C, [preset, temperature], 0x40);
    public bool SetMetering(byte mode) => Send(Camera, 0x02, 0x22, [mode], 0x40);
    public bool SetAeLock(bool locked) => Send(Camera, 0x02, 0x68, [(byte)(locked ? 1 : 0)], 0x40);
    public bool SetImageLevel(byte command, byte value) =>
        (command is 0x38 or 0x3A or 0x3C) && value <= 6 && Send(Camera, 0x02, command, [value], 0x40);

    // ---- gimbal -----------------------------------------------------------
    internal static byte[] GimbalSpeedPayload(short yaw, short pitch)
    {
        byte[] data = [0, 0, 0, 0, 0, 0, 0x80];
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(), yaw);
        BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(4), pitch);
        return data;
    }

    public bool SetGimbalSpeed(short yaw, short pitch) => Send(Gimbal, 0x04, 0x0C, GimbalSpeedPayload(yaw, pitch));

    public bool SetGimbal(int yaw, int roll, int pitch)
    {
        var b = new byte[10];
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(0), (short)yaw);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(2), (short)roll);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(4), (short)pitch);
        b[8] = 0x01;
        return Send(Gimbal, 0x04, 0x0A, b);
    }

    public void CenterGimbal() => SetGimbal(0, 0, 0);

    public void Dispose()
    {
        _running = false;
        try { _sock?.Close(); } catch { }
        _sock = null;
        Online = false;
    }
}
