using System.Diagnostics;
using Sluice.Media;
using static Sluice.Engine.Tests.Harness;

namespace Sluice.Engine.Tests;

/// <summary>
/// Garden's first finished stream download played sound with no picture. These cover the
/// ways that happens: segments disguised as images, an audio-only rendition offered as a
/// quality, a video track ffmpeg drops, and a raw .ts saved under an .mp4 name.
/// </summary>
public static class VideoTrackTests
{
    public static async Task RunAllAsync()
    {
        Console.WriteLine();
        Console.WriteLine("keeping the picture");
        await RunAsync("strips an image header from a disguised TS segment", StripsDisguise);
        await RunAsync("leaves plain TS, fragmented MP4 and other data alone", LeavesRealSegmentsAlone);
        await RunAsync("an audio-only rendition is not offered as a video quality", AudioOnlyRendition);
        await RunAsync("reads stream kinds from ffmpeg's description", ParsesStreamKinds);
        await RunAsync("downloads disguised segments with picture and sound", DisguisedSegmentsEndToEnd);
        await RunAsync("without ffmpeg a stream is saved as .ts, not a mislabelled .mp4", NoFfmpegSavesTs);
    }

    // A real 1x1 PNG, the kind these hosts put in front of each segment.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");

    private static byte[] FakeTs(int packets)
    {
        var data = new byte[packets * 188];
        for (int i = 0; i < packets; i++)
        {
            data[i * 188] = 0x47;
            data[i * 188 + 1] = (byte)(i % 200 + 1);   // never another sync byte
        }
        return data;
    }

    private static Task StripsDisguise()
    {
        var ts = FakeTs(10);
        var disguised = Png.Concat(ts).ToArray();
        Equal(Png.Length, TsCleaner.JunkLength(disguised), "the cut lands on the first packet");
        True(TsCleaner.Clean(disguised).AsSpan().SequenceEqual(ts), "what is left is the transport stream");
        return Task.CompletedTask;
    }

    private static Task LeavesRealSegmentsAlone()
    {
        var ts = FakeTs(10);
        True(ReferenceEquals(ts, TsCleaner.Clean(ts)), "a plain TS segment is untouched");

        var fmp4 = new byte[4096];
        new byte[] { 0, 0, 0, 24 }.CopyTo(fmp4, 0);
        "styp"u8.ToArray().CopyTo(fmp4, 4);
        fmp4[1000] = 0x47; fmp4[1188] = 0x47; fmp4[1376] = 0x47;   // an accidental sync pattern
        Equal(0, TsCleaner.JunkLength(fmp4), "a fragmented MP4 segment is untouched");

        var random = new byte[3000];
        new Random(7).NextBytes(random);
        for (int i = 0; i < random.Length; i++) if (random[i] == 0x47) random[i] = 0x48;
        Equal(0, TsCleaner.JunkLength(random), "data with no packet run is untouched");
        return Task.CompletedTask;
    }

    private static Task AudioOnlyRendition()
    {
        const string master = """
            #EXTM3U
            #EXT-X-STREAM-INF:BANDWIDTH=96000,CODECS="mp4a.40.2"
            audio.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=900000,CODECS="avc1.4d401f,mp4a.40.2"
            low.m3u8
            #EXT-X-STREAM-INF:BANDWIDTH=2500000,CODECS="avc1.640028,mp4a.40.2"
            high.m3u8
            """;
        var m = HlsParser.Parse(master, "https://cdn.example/m.m3u8");
        var offered = StreamSelector.OfferedQualities(m);
        Equal(2, offered.Count, "only the two renditions with a picture are offered");
        True(offered.All(v => !v.Url.EndsWith("audio.m3u8")), "the sound-only one is not a quality");
        Equal("https://cdn.example/high.m3u8", StreamSelector.Best(m).Video.Url, "best is the sharpest video");
        return Task.CompletedTask;
    }

    private static Task ParsesStreamKinds()
    {
        const string output = """
            Input #0, mpegts, from 'x.ts':
              Duration: 00:00:06.00, start: 1.400000, bitrate: 300 kb/s
              Program 1
                Stream #0:0[0x100]: Video: h264 (High) ([27][0][0][0] / 0x001B), yuv420p, 320x240, 15 fps
                Stream #0:1[0x101](und): Audio: aac (LC) ([15][0][0][0] / 0x000F), 44100 Hz, mono
            At least one output file must be specified
            """;
        var kinds = Ffmpeg.ParseStreamKinds(output);
        Equal(2, kinds.Count, "two streams");
        Equal("video", kinds[0], "the first is the picture");
        Equal("audio", kinds[1], "the second is the sound");
        return Task.CompletedTask;
    }

    /// <summary>Build a real 6-second HLS stream, then disguise every segment as a .png.</summary>
    private static async Task<(string Dir, string Ffmpeg)?> BuildDisguisedStream(string label)
    {
        var ffmpeg = Ffmpeg.Locate();
        if (ffmpeg is null)
        {
            Console.WriteLine("        (skipped: no ffmpeg on this machine)");
            return null;
        }

        var dir = FreshDir(label);
        var streamDir = Path.Combine(dir, "stream");
        Directory.CreateDirectory(streamDir);
        await Run(ffmpeg,
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc=size=320x240:rate=15:duration=6",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "15", "-c:a", "aac", "-shortest",
            "-f", "hls", "-hls_time", "2", "-hls_playlist_type", "vod",
            "-hls_segment_filename", Path.Combine(streamDir, "seg%03d.ts"),
            Path.Combine(streamDir, "index.m3u8"));

        foreach (var ts in Directory.GetFiles(streamDir, "seg*.ts"))
        {
            File.WriteAllBytes(Path.ChangeExtension(ts, ".png"), Png.Concat(File.ReadAllBytes(ts)).ToArray());
            File.Delete(ts);
        }
        var playlist = File.ReadAllText(Path.Combine(streamDir, "index.m3u8")).Replace(".ts", ".png");
        File.WriteAllText(Path.Combine(streamDir, "index.m3u8"), playlist);
        return (dir, ffmpeg);
    }

    private static async Task DisguisedSegmentsEndToEnd()
    {
        if (await BuildDisguisedStream("disguised-hls") is not var (dir, ffmpeg)) return;
        var outDir = Path.Combine(dir, "out");

        await using var server = new StaticFileServer(dir);
        using var http = new HttpClient();
        var result = await new MediaDownloadService(http, 4).DownloadAsync(new MediaDownloadRequest
        {
            Url = server.BaseUrl + "stream/index.m3u8",
            SaveFolder = outDir,
            FileName = "film",
            Container = "mp4"
        });

        True(result.Success, $"download succeeded: {result.Error}");
        var kinds = await Ffmpeg.StreamKindsAsync(ffmpeg, result.FilePath!);
        True(kinds.Contains("video"), $"the saved film has its picture ({string.Join(",", kinds)})");
        True(kinds.Contains("audio"), $"and its sound ({string.Join(",", kinds)})");
        Directory.Delete(dir, true);
    }

    private static async Task NoFfmpegSavesTs()
    {
        if (await BuildDisguisedStream("no-ffmpeg-hls") is not var (dir, ffmpeg)) return;
        var outDir = Path.Combine(dir, "out");

        await using var server = new StaticFileServer(dir);
        using var http = new HttpClient();

        // Hide ffmpeg from Locate(), which only looks next to the app, in Sluice's own
        // folder and on PATH.
        var path = Environment.GetEnvironmentVariable("PATH");
        MediaDownloadResult result;
        try
        {
            Environment.SetEnvironmentVariable("PATH", "");
            if (Ffmpeg.Locate() is not null)
            {
                Console.WriteLine("        (skipped: ffmpeg is installed where PATH cannot hide it)");
                Directory.Delete(dir, true);
                return;
            }
            result = await new MediaDownloadService(http, 4).DownloadAsync(new MediaDownloadRequest
            {
                Url = server.BaseUrl + "stream/index.m3u8",
                SaveFolder = outDir,
                FileName = "film",
                Container = "mp4"
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
        }

        True(result.Success, $"download succeeded: {result.Error}");
        Equal(".ts", Path.GetExtension(result.FilePath), "named for what it really is");
        var kinds = await Ffmpeg.StreamKindsAsync(ffmpeg, result.FilePath!);
        True(kinds.Contains("video") && kinds.Contains("audio"),
            $"and it still holds picture and sound ({string.Join(",", kinds)})");
        Directory.Delete(dir, true);
    }

    private static async Task Run(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var err = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new Exception($"{exe} failed: {err}");
    }
}
