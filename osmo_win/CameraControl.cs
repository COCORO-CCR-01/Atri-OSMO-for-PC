using System;
using System.Net;
using System.Net.Sockets;

namespace OsmoWin;

/// <summary>Camera encoder control channel (TCP 2001): MAC whitelist + bitrate/IDR kick.</summary>
public sealed class CameraControl : IDisposable
{
    public const int Port = 2001;
    private readonly string _ip;
    private readonly string? _sourceIp;
    private ushort _seq;

    public CameraControl(string ip, string? sourceIp = null)
    {
        _ip = ip;
        _sourceIp = sourceIp;
    }

    private Socket Connect()
    {
        var sock = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (!string.IsNullOrEmpty(_sourceIp))
            sock.Bind(new IPEndPoint(IPAddress.Parse(_sourceIp), 0));
        sock.Connect(new IPEndPoint(IPAddress.Parse(_ip), Port));
        sock.NoDelay = true;
        return sock;
    }

    public bool Alive()
    {
        try { using var s = Connect(); return true; }
        catch { return false; }
    }

    public void Rpc(byte cmdSet, byte cmdId, byte[] data)
    {
        var pkt = Duml.Build(0x02, 0x08, cmdSet, cmdId, data, _seq++);
        try
        {
            using var s = Connect();
            s.Send(pkt);
            s.ReceiveTimeout = 350;
            var tmp = new byte[256];
            try { s.Receive(tmp); } catch { }
        }
        catch { }
    }

    public void SetRemoteMac(string mac)
    {
        var parts = mac.Split(':', '-');
        var raw = new byte[6];
        for (int i = 0; i < 6; i++) raw[i] = Convert.ToByte(parts[i], 16);
        Rpc(0x07, 0x11, raw);
    }

    public void SetBitrate(uint bps)
    {
        var b = new byte[4];
        BitConverter.GetBytes(bps).CopyTo(b, 0);
        Rpc(0x08, 0x11, b);
    }

    public void Dispose() { }
}
