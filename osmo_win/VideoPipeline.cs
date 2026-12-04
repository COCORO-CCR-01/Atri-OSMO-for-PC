using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OsmoWin;

/// <summary>udt_cam.exe relay + ffmpeg decode into BGRA frames.</summary>
public sealed class VideoPipeline : IDisposable
{
    public const int Width = 1280;
    public const int Height = 720;

    private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "osmowin.log");
    internal static void Log(string m)
    {
        try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + m + Environment.NewLine); }
        catch { }
    }

    private Process? _udt;
    private Process? _ffmpeg;
    private Thread? _reader;
    private volatile bool _running;

    public event Action<byte[]>? FrameReady;
    public bool Running => _running;
    public int Frames { get; private set; }

    private static string BaseDir => AppContext.BaseDirectory;

    private static string FindExe(string name, params string?[] candidates)
    {
        foreach (var c in candidates)
            if (!string.IsNullOrEmpty(c) && File.Exists(c)) return c!;
        return name;
    }

    internal static string FindUdt()
    {
        var root = Path.GetFullPath(Path.Combine(BaseDir, "..", "..", "..", ".."));
        var exe = FindExe("udt_cam.exe",
            Path.Combine(BaseDir, "udt_cam.exe"),
            Path.Combine(root, "osmo_stream", "bin", "udt_cam.exe"),
            Path.Combine(root, "..", "osmo_stream", "bin", "udt_cam.exe"));
        Log("udt exe = " + exe + " exists=" + File.Exists(exe));
        return exe;
    }

    private static string FindFfmpeg()
    {
        string? py = null;
        try
        {
            var pyRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                      "Programs", "Python");
            if (Directory.Exists(pyRoot))
            {
                foreach (var d in Directory.GetDirectories(pyRoot))
                {
                    var bin = Path.Combine(d, "Lib", "site-packages", "imageio_ffmpeg", "binaries");
                    if (!Directory.Exists(bin)) continue;
                    var files = Directory.GetFiles(bin, "ffmpeg*.exe");
                    if (files.Length > 0) { py = files[0]; break; }
                }
            }
        }
        catch (Exception ex) { Log("ffmpeg search: " + ex.Message); }
        var exe = FindExe("ffmpeg.exe", Path.Combine(BaseDir, "ffmpeg.exe"), py);
        Log("ffmpeg exe = " + exe + " exists=" + File.Exists(exe));
        return exe;
    }

    public static string FindFfmpegPublic() => FindFfmpeg();

    public void Start(string cameraIp, string? bindIp, int relayPort = 9100)
    {
        Stop();
        try { StartCore(cameraIp, bindIp, relayPort); }
        catch (Exception ex) { Log("START FAIL " + ex); }
    }

    private void StartCore(string cameraIp, string? bindIp, int relayPort)
    {
        var udt = FindUdt();
        var udtArgs = $"{cameraIp} 9000 {relayPort} {(string.IsNullOrEmpty(bindIp) ? "" : bindIp)}";
        Log("start udt: " + udtArgs);
        _udt = Process.Start(new ProcessStartInfo(udt, udtArgs)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        });
        if (_udt != null)
        {
            _udt.ErrorDataReceived += (_, e) => { if (e.Data != null) Log("udt: " + e.Data); };
            _udt.BeginErrorReadLine();
            _udt.OutputDataReceived += (_, e) => { if (e.Data != null) Log("udt out: " + e.Data); };
            _udt.BeginOutputReadLine();
        }
        Thread.Sleep(700);

        var ff = FindFfmpeg();
        var ffArgs = "-hide_banner -loglevel warning -fflags nobuffer -flags low_delay " +
                     $"-f h264 -i tcp://127.0.0.1:{relayPort} -f rawvideo -pix_fmt bgra -";
        Log("start ffmpeg: " + ffArgs);
        _ffmpeg = Process.Start(new ProcessStartInfo(ff, ffArgs)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        });
        if (_ffmpeg == null) { Log("ffmpeg not started"); return; }
        _ffmpeg.ErrorDataReceived += (_, e) => { if (e.Data != null) Log("ffmpeg: " + e.Data); };
        _ffmpeg.BeginErrorReadLine();
        _running = true;
        _reader = new Thread(() => ReadLoop(_ffmpeg.StandardOutput.BaseStream)) { IsBackground = true };
        _reader.Start();
        Log("pipeline started");
    }

    private void ReadLoop(Stream stdout)
    {
        var buf = new byte[Width * Height * 4];
        while (_running)
        {
            int read = 0;
            try
            {
                while (read < buf.Length)
                {
                    int n = stdout.Read(buf, read, buf.Length - read);
                    if (n <= 0) { Log("ffmpeg stdout eof"); _running = false; return; }
                    read += n;
                }
            }
            catch (Exception ex) { Log("read fail " + ex.Message); _running = false; return; }

            var copy = new byte[buf.Length];
            Buffer.BlockCopy(buf, 0, copy, 0, buf.Length);
            Frames++;
            FrameReady?.Invoke(copy);
        }
    }

    public void Stop()
    {
        _running = false;
        try { if (_ffmpeg != null && !_ffmpeg.HasExited) _ffmpeg.Kill(true); } catch { }
        try { if (_udt != null && !_udt.HasExited) _udt.Kill(true); } catch { }
        _ffmpeg = null;
        _udt = null;
    }

    public void Dispose() => Stop();
}
