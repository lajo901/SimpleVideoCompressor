using System.Diagnostics;
using System.Globalization;

namespace SimpleVideoCompressor;

public static class Ffmpeg
{
    public static string FfmpegPath =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffmpeg.exe");

    public static string FfprobePath =>
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ffprobe.exe");

    public sealed record MediaInfo(
        double DurationSec,
        int Width,
        int Height,
        double Fps,
        long? VideoBitrateBps,
        long? AudioBitrateBps,
        string VideoCodec,
        bool HasAudio,
        string? ColorPrimaries,
        string? ColorTransfer,
        string? ColorSpace
    );

    public static async Task<MediaInfo> GetMediaInfoAsync(string inputPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FfprobePath,
            Arguments =
                "-v error " +
                "-show_entries format=duration " +
                "-show_entries stream=index,codec_type,codec_name,bit_rate,width,height,avg_frame_rate,r_frame_rate,color_primaries,color_transfer,color_space " +
                "-of default=nw=1 " +
                $"\"{inputPath}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var p = Process.Start(psi)!;
        string text = await p.StandardOutput.ReadToEndAsync().ConfigureAwait(false);
        await p.WaitForExitAsync().ConfigureAwait(false);

        double duration = 0;
        int width = 0, height = 0;
        double fps = 0;
        long? vbr = null;
        long? abr = null;
        string vcodec = "";
        bool hasAudio = false;

        string? cprim = null;
        string? ctrc = null;
        string? cspc = null;

        string currentType = "";
        bool gotVideo = false, gotAudio = false;

        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            int eq = line.IndexOf('=');
            if (eq <= 0) continue;

            string key = line[..eq];
            string val = line[(eq + 1)..];

            if (key == "duration")
            {
                if (double.TryParse(val, NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
                    duration = d;
                continue;
            }

            if (key == "codec_type")
            {
                currentType = val;
                continue;
            }

            if (currentType == "video" && !gotVideo)
            {
                if (key == "codec_name") vcodec = val;

                if (key == "width" && int.TryParse(val, out var w)) width = w;
                if (key == "height" && int.TryParse(val, out var h)) height = h;

                if ((key == "avg_frame_rate" || key == "r_frame_rate") && fps <= 0)
                    fps = ParseFps(val);

                if (key == "bit_rate" && long.TryParse(val, out var b)) vbr = b;

                if (key == "color_primaries") cprim = val;
                if (key == "color_transfer") ctrc = val;
                if (key == "color_space") cspc = val;

                if (width > 0 && height > 0 && (fps > 0 || vbr.HasValue))
                    gotVideo = true;

                continue;
            }

            if (currentType == "audio" && !gotAudio)
            {
                hasAudio = true;
                if (key == "bit_rate" && long.TryParse(val, out var b)) abr = b;
                gotAudio = true;
                continue;
            }
        }

        if (fps <= 0) fps = 30;

        return new MediaInfo(
            DurationSec: duration,
            Width: width,
            Height: height,
            Fps: fps,
            VideoBitrateBps: vbr,
            AudioBitrateBps: abr,
            VideoCodec: vcodec,
            HasAudio: hasAudio,
            ColorPrimaries: cprim,
            ColorTransfer: ctrc,
            ColorSpace: cspc
        );
    }

    private static double ParseFps(string frac)
    {
        var parts = frac.Split('/');
        if (parts.Length != 2) return 0;

        if (!double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var n)) return 0;
        if (!double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var d)) return 0;
        if (d == 0) return 0;
        return n / d;
    }

    public static async Task<int> RunWithProgressAsync(
        string argsWithoutProgress,
        double durationSec,
        Action<double> onProgress01,
        CancellationToken ct,
        ProcessPriorityClass priority = ProcessPriorityClass.BelowNormal)
    {
        return await Task.Run(async () =>
        {
            var psi = new ProcessStartInfo
            {
                FileName = FfmpegPath,
                Arguments = argsWithoutProgress + " -progress pipe:1 -nostats",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var p = new Process { StartInfo = psi };
            p.Start();

            try { p.PriorityClass = priority; } catch { }

            _ = Task.Run(async () =>
            {
                _ = await p.StandardError.ReadToEndAsync().ConfigureAwait(false);
            }, ct);

            long lastUpdate = Environment.TickCount64;

            while (!p.StandardOutput.EndOfStream)
            {
                ct.ThrowIfCancellationRequested();

                var line = await p.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line == null) continue;

                if (line.StartsWith("out_time_ms=") &&
                    long.TryParse(line["out_time_ms=".Length..], out var us))
                {
                    long now = Environment.TickCount64;
                    if (now - lastUpdate > 100)
                    {
                        lastUpdate = now;

                        double sec = us / 1_000_000d;
                        double prog = durationSec > 0
                            ? Math.Clamp(sec / durationSec, 0, 1)
                            : 0;

                        onProgress01(prog);
                    }
                }
            }

            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            return p.ExitCode;

        }, ct).ConfigureAwait(false);
    }
}