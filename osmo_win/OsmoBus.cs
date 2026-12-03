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

    public bool Online { get; private set; }
    public int Pitch { get; private set; }
    public int Roll { get; private set; }
    public int Yaw { get; private set; }
    public byte[]? CameraState { get; private set; }
    public byte[]? LensState { get; private set; }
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
        if (p.Src == 0x04 && p.CmdSet == 0x04 && p.CmdId == 0x05 && p.Data.Length >= 6)
        {
            Pitch = BinaryPrimitives.ReadInt16LittleEndian(p.Data.AsSpan(0));
            Roll = BinaryPrimitives.ReadInt16LittleEndian(p.Data.AsSpan(2));
            Yaw = BinaryPrimitives.ReadInt16LittleEndian(p.Data.AsSpan(4));
            Telemetry?.Invoke();
        }
        else if (p.Src == Camera && p.CmdSet == 0x02 && (p.Flags & 0x80) == 0)
        {
            if (p.CmdId == 0x81) CameraState = p.Data;
            else if (p.CmdId == 0x87) LensState = p.Data;
            Telemetry?.Invoke();
        }
    }

    public void Send(byte dst, byte cmdSet, byte cmdId, byte[]? data = null)
    {
        var sock = _sock;
        if (sock == null || !Online) return;
        var pkt = Duml.Build(App, dst, cmdSet, cmdId, data ?? Array.Empty<byte>(), _seq++);
        try { sock.Send(pkt); } catch { }
    }

    // ---- camera -----------------------------------------------------------
    public void EnsureManual() => Send(Camera, 0x02, 0x1E, new byte[] { 1 });
    public void SetExposureMode(byte mode) => Send(Camera, 0x02, 0x1E, new[] { mode });
    public void SetIso(byte code) => Send(Camera, 0x02, 0x2A, new[] { code });

    public void SetAperture(double f)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)Math.Round(f * 100));
        Send(Camera, 0x02, 0x26, b);
    }

    public void SetShutterRecip(int denominator)
    {
        int d = Math.Clamp(denominator, 1, 255);
        Send(Camera, 0x02, 0x28, new byte[] { 0x01, (byte)d, 0x80, 0x00 });
    }

    public void SetFocusPoint(double u, double v)
    {
        var b = new byte[8];
        BitConverter.GetBytes((float)u).CopyTo(b, 0);
        BitConverter.GetBytes((float)v).CopyTo(b, 4);
        Send(Camera, 0x02, 0x30, b);
    }

    public void SetFocusModeAf() => Send(Camera, 0x02, 0x24, new byte[] { 1 });
    public void TriggerAf() => Send(Camera, 0x02, 0x05, new byte[] { 0x03 });
    public void SetVideoFormat(byte resolution, byte frameRate) =>
        Send(Camera, 0x02, 0x18, new[] { resolution, frameRate });

    public void SetWorkMode(byte mode) => Send(Camera, 0x02, 0x10, new[] { mode });
    public void CapturePhoto() => Send(Camera, 0x02, 0x01, new byte[] { 1 });
    public void SetRecording(bool on) => Send(Camera, 0x02, 0x02, new[] { (byte)(on ? 1 : 0) });
    public void SetWhiteBalance(byte idx) => Send(Camera, 0x02, 0x2C, new[] { idx });
    public void SetSharpness(byte v) => Send(Camera, 0x02, 0x38, new[] { v });

    // ---- gimbal -----------------------------------------------------------
    public void SetGimbal(int yaw, int roll, int pitch)
    {
        var b = new byte[10];
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(0), (short)yaw);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(2), (short)roll);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(4), (short)pitch);
        b[8] = 0x01;
        Send(Gimbal, 0x04, 0x0A, b);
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
