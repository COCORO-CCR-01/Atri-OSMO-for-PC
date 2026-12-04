using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OsmoWin;

internal static class TrailRender
{
    // MP4 at constant FPS can represent durations only in whole video frames.
    internal static async Task RenderAsync(string directory, long frameCount, int fps, double? outputSeconds,
        CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameCount);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fps);
        long outputCount = frameCount;
        if (outputSeconds is double seconds)
        {
            if (!double.IsFinite(seconds) || seconds <= 0) throw new ArgumentOutOfRangeException(nameof(outputSeconds));
            double frames = Math.Round(seconds * fps, MidpointRounding.AwayFromZero);
            // Limit only to what the frame counter itself can represent.
            if (!double.IsFinite(frames) || frames >= (double)long.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(outputSeconds), "输出帧数不可表示。");
            outputCount = Math.Max(1L, (long)frames);
        }

        token.ThrowIfCancellationRequested();
        string root = Path.GetFullPath(directory);
        string destination = Path.Combine(root, "timelapse.mp4");
        if (Path.Exists(destination)) throw new IOException("timelapse.mp4 已存在，不会覆盖。");
        string temporary = Path.Combine(root, $".timelapse-{Guid.NewGuid():N}.part.mp4");
        var start = new ProcessStartInfo(VideoPipeline.FindFfmpegPublic())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-xerror", "-n", "-progress", "pipe:1", "-f", "image2pipe",
            "-framerate", fps.ToString(CultureInfo.InvariantCulture), "-c:v", "mjpeg", "-i", "pipe:0", "-an",
            "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2", "-c:v", "libx264", "-pix_fmt", "yuv420p",
            "-movflags", "+faststart", "-f", "mp4", temporary })
            start.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = start };
        bool started = false;
        try
        {
            if (!process.Start()) throw new IOException("无法启动 FFmpeg。");
            started = true;
            var errors = process.StandardError.ReadToEndAsync();
            var encodedFrames = ReadEncodedFramesAsync(process.StandardOutput);
            using var cancel = token.Register(() => Stop(process));
            try
            {
                var input = process.StandardInput.BaseStream;
                for (long i = 0; i < outputCount; i++)
                {
                    token.ThrowIfCancellationRequested();
                    long index = SourceIndex(i, frameCount, outputCount);
                    string path = Path.Combine(root, $"frame_{index.ToString("D8", CultureInfo.InvariantCulture)}.jpg");
                    await using var photo = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                        65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    if (photo.Length == 0) throw new InvalidDataException($"照片为空：{Path.GetFileName(path)}");
                    await CopyPrimaryJpegAsync(photo, input, token).ConfigureAwait(false);
                }
                process.StandardInput.Close();
            }
            catch (IOException) when (process.HasExited && !token.IsCancellationRequested)
            {
                string message = (await errors.ConfigureAwait(false)).Trim();
                if (message.Length != 0) throw new IOException($"FFmpeg 合成失败：{message}");
                throw;
            }
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            string stderr = (await errors.ConfigureAwait(false)).Trim();
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0) throw new IOException($"FFmpeg 合成失败（退出码 {process.ExitCode}）：{stderr}");
            if (await encodedFrames.ConfigureAwait(false) != outputCount)
                throw new IOException($"合成视频帧数不符，预期 {outputCount} 帧。");
            if (!File.Exists(temporary) || new FileInfo(temporary).Length == 0)
                throw new IOException("FFmpeg 未生成视频。");
            File.Move(temporary, destination, overwrite: false);
        }
        catch (IOException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        finally
        {
            if (started && !process.HasExited)
            {
                Stop(process);
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task CopyPrimaryJpegAsync(FileStream photo, Stream output, CancellationToken token)
    {
        long end;
        using (var scan = new BufferedStream(photo, 65536))
        {
            int Read() => scan.ReadByte() is int b and >= 0 ? b : throw new InvalidDataException("JPEG 主图被截断。");
            if (Read() != 255 || Read() != 216) throw new InvalidDataException("缺少 JPEG 主图头。");
            bool entropy = false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int value = Read();
                if (value != 255)
                {
                    if (!entropy) throw new InvalidDataException("JPEG 标记不正确。");
                    continue;
                }
                int marker;
                do { marker = Read(); } while (marker == 255);
                if (entropy && (marker == 0 || marker is >= 208 and <= 215)) continue;
                if (marker == 217) { end = scan.Position; break; }
                if (marker is 0 or 216) throw new InvalidDataException("JPEG 标记不正确。");
                if (marker == 1) continue;
                int length = (Read() << 8) | Read();
                if (length < 2 || scan.Position + length - 2 > scan.Length) throw new InvalidDataException("JPEG 段长度异常。");
                scan.Seek(length - 2, SeekOrigin.Current);
                entropy = marker == 218;
            }
            scan.Position = 0;
            var data = new byte[65536];
            while (end > 0)
            {
                int n = (int)Math.Min(end, data.Length);
                await scan.ReadExactlyAsync(data.AsMemory(0, n), token).ConfigureAwait(false);
                await output.WriteAsync(data.AsMemory(0, n), token).ConfigureAwait(false);
                end -= n;
            }
        }
    }

    private static async Task<long> ReadEncodedFramesAsync(StreamReader output)
    {
        long frameCount = -1;
        while (await output.ReadLineAsync().ConfigureAwait(false) is { } line)
            if (line.StartsWith("frame=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out long count))
                frameCount = count;
        return frameCount;
    }

    private static long SourceIndex(long outputIndex, long sourceCount, long outputCount)
    {
        if (outputCount == 1) return 1 + (sourceCount - 1) / 2;
        // Nearest uniformly spaced sample including both endpoints; Int128 avoids overflow.
        Int128 intervals = outputCount - 1;
        return 1 + (long)(((Int128)outputIndex * (sourceCount - 1) + intervals / 2) / intervals);
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
