using System.Diagnostics;
using Sluice.Media;
using static Sluice.Engine.Tests.Harness;

namespace Sluice.Engine.Tests;

public static class MediaTests
{
    public static async Task RunAllAsync()
    {
        Console.WriteLine();
        Console.WriteLine("hls parsing");
        await RunAsync("reads a master playlist's renditions", MasterPlaylist);
        await RunAsync("keeps commas inside quoted CODECS", CodecsComma);
        await RunAsync("reads segments, byte ranges and the init segment", MediaPlaylist);
        await RunAsync("derives the AES-128 IV from the sequence number", IvDerivation);

        Console.WriteLine();
        Console.WriteLine("drm refusal");
        await RunAsync("accepts plain AES-128", AcceptsAes128);
        await RunAsync("refuses SAMPLE-AES", RefusesSampleAes);
        await RunAsync("refuses a Widevine key format", RefusesWidevine);
        await RunAsync("refuses a FairPlay skd:// key", RefusesFairPlay);
        await RunAsync("refuses a DASH manifest with ContentProtection", RefusesDashDrm);

        Console.WriteLine();
        Console.WriteLine("dash parsing");
        await RunAsync("expands a SegmentTemplate timeline", DashTimeline);
        await RunAsync("substitutes $Number%05d$ and $RepresentationID$", DashSubstitution);
        await RunAsync("parses an ISO-8601 duration", IsoDuration);

        Console.WriteLine();
        Console.WriteLine("quality selection");
        await RunAsync("offers one entry per distinct height", QualityDedup);
        await RunAsync("pairs video with the audio group it names", AudioPairing);

        Console.WriteLine();
        Console.WriteLine("end to end");
        await RunAsync("downloads and muxes a real HLS stream", EndToEndHls);
        await RunAsync("keeps writing while one early segment lags", SlowSegmentDoesNotHang);
        await RunAsync("reports a failed segment as an error, not a pause", FailedSegmentIsAnError);
    }

    // ---- hls ---------------------------------------------------------------

    private const string Master = """
        #EXTM3U
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="English",LANGUAGE="en",DEFAULT=YES,URI="audio/en.m3u8"
        #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="aud",NAME="French",LANGUAGE="fr",URI="audio/fr.m3u8"
        #EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,CODECS="avc1.64001e,mp4a.40.2",AUDIO="aud"
        360p.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=2400000,RESOLUTION=1280x720,CODECS="avc1.64001f,mp4a.40.2",AUDIO="aud",FRAME-RATE=29.970
        720p.m3u8
        #EXT-X-STREAM-INF:BANDWIDTH=5200000,RESOLUTION=1920x1080,CODECS="avc1.640028,mp4a.40.2",AUDIO="aud"
        1080p.m3u8
        """;

    private static Task MasterPlaylist()
    {
        var m = HlsParser.Parse(Master, "https://example.test/stream/master.m3u8");
        True(m.IsMultiVariant, "recognised as a master playlist");
        Equal(3, m.Video.Count(), "three video renditions");
        Equal(2, m.Audio.Count(), "two audio tracks");

        var top = m.Video.OrderByDescending(v => v.Height).First();
        Equal(1920, top.Width ?? 0, "width parsed");
        Equal(1080, top.Height ?? 0, "height parsed");
        Equal(5200000, top.Bandwidth ?? 0, "bandwidth parsed");
        Equal("aud", top.AudioGroupId, "audio group carried");
        Equal("https://example.test/stream/1080p.m3u8", top.Url, "relative URI resolved");

        var french = m.Audio.First(a => a.Language == "fr");
        Equal("https://example.test/stream/audio/fr.m3u8", french.Url, "nested path resolved");
        return Task.CompletedTask;
    }

    private static Task CodecsComma()
    {
        var m = HlsParser.Parse(Master, "https://example.test/master.m3u8");
        var v = m.Video.First();
        Equal("avc1.64001e,mp4a.40.2", v.Codecs, "the comma inside quotes survived the split");

        var fps = m.Video.First(x => x.Height == 720).FrameRate ?? 0;
        True(Math.Abs(fps - 29.970) < 0.001, $"frame rate parsed, got {fps}");
        return Task.CompletedTask;
    }

    private static Task MediaPlaylist()
    {
        const string playlist = """
            #EXTM3U
            #EXT-X-VERSION:7
            #EXT-X-TARGETDURATION:4
            #EXT-X-MEDIA-SEQUENCE:0
            #EXT-X-MAP:URI="init.mp4"
            #EXTINF:4.000,
            seg0.m4s
            #EXTINF:4.000,
            #EXT-X-BYTERANGE:1000@2000
            seg1.m4s
            #EXTINF:2.500,
            seg2.m4s
            #EXT-X-ENDLIST
            """;

        var m = HlsParser.Parse(playlist, "https://example.test/v/play.m3u8");
        True(!m.IsMultiVariant, "recognised as a media playlist");
        True(!m.IsLive, "EXT-X-ENDLIST means it is not live");
        Equal(4, m.Segments.Count, "init segment plus three media segments");

        True(m.Segments[0].IsInitialisation, "first entry is the init segment");
        Equal("https://example.test/v/init.mp4", m.Segments[0].Url, "init URI resolved");

        Equal(2000, m.Segments[2].ByteRangeOffset ?? -1, "byte-range offset");
        Equal(1000, m.Segments[2].ByteRangeLength ?? -1, "byte-range length");

        True(Math.Abs((m.TotalDuration ?? 0) - 10.5) < 0.001,
            $"total duration summed, got {m.TotalDuration}");
        Equal(0, m.Segments[1].SequenceNumber, "sequence numbering starts at MEDIA-SEQUENCE");
        Equal(1, m.Segments[2].SequenceNumber, "and increments per media segment");
        return Task.CompletedTask;
    }

    private static Task IvDerivation()
    {
        var iv = SegmentCrypto.IvFromSequence(1);
        Equal(16, iv.Length, "IV is 128 bits");
        Equal(1, iv[15], "sequence number sits in the low byte, big-endian");
        Equal(0, iv[0], "high bytes are zero");

        var big = SegmentCrypto.IvFromSequence(258);
        Equal(1, big[14], "0x0102 high byte");
        Equal(2, big[15], "0x0102 low byte");
        return Task.CompletedTask;
    }

    // ---- drm ---------------------------------------------------------------

    private static Task AcceptsAes128()
    {
        var (kind, system) = DrmGuard.ClassifyHlsKey("AES-128", null, "https://example.test/key.bin");
        Equal(ProtectionKind.Aes128, kind, "plain AES-128 is delivery encryption, not DRM");
        True(system is null, "no DRM system named");

        const string playlist = """
            #EXTM3U
            #EXT-X-KEY:METHOD=AES-128,URI="https://example.test/key.bin",IV=0x0123456789ABCDEF0123456789ABCDEF
            #EXTINF:4.000,
            seg0.ts
            #EXT-X-ENDLIST
            """;
        var m = HlsParser.Parse(playlist, "https://example.test/p.m3u8");
        Equal(ProtectionKind.Aes128, m.Protection, "playlist marked AES-128");
        Equal(16, m.Segments[0].Encryption!.Iv!.Length, "explicit IV parsed from hex");
        return Task.CompletedTask;
    }

    private static Task RefusesSampleAes()
    {
        var (kind, _) = DrmGuard.ClassifyHlsKey("SAMPLE-AES", null, "https://example.test/k");
        Equal(ProtectionKind.Drm, kind, "SAMPLE-AES is treated as DRM");
        return Task.CompletedTask;
    }

    private static Task RefusesWidevine()
    {
        var (kind, system) = DrmGuard.ClassifyHlsKey(
            "SAMPLE-AES", "urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed", "data:text/plain;base64,AAAA");
        Equal(ProtectionKind.Drm, kind, "refused");
        Equal("Widevine", system, "named correctly");

        const string playlist = """
            #EXTM3U
            #EXT-X-KEY:METHOD=SAMPLE-AES,KEYFORMAT="urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed",URI="data:x"
            #EXTINF:4.000,
            seg0.ts
            #EXT-X-ENDLIST
            """;
        try
        {
            HlsParser.Parse(playlist, "https://example.test/p.m3u8");
            throw new Exception("expected a ProtectedContentException");
        }
        catch (ProtectedContentException ex)
        {
            True(ex.Message.Contains("Widevine"), "the error names the system");
            True(ex.Message.Contains("does not remove DRM"), "and says why plainly");
        }
        return Task.CompletedTask;
    }

    private static Task RefusesFairPlay()
    {
        var (kind, system) = DrmGuard.ClassifyHlsKey("SAMPLE-AES", null, "skd://keyserver/abc");
        Equal(ProtectionKind.Drm, kind, "refused");
        Equal("FairPlay", system, "skd:// recognised as FairPlay");
        return Task.CompletedTask;
    }

    private static Task RefusesDashDrm()
    {
        const string mpd = """
            <?xml version="1.0"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT30S">
              <Period>
                <AdaptationSet mimeType="video/mp4">
                  <ContentProtection schemeIdUri="urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed"/>
                  <Representation id="v0" bandwidth="1000000" width="640" height="360"/>
                </AdaptationSet>
              </Period>
            </MPD>
            """;
        try
        {
            DashParser.Parse(mpd, "https://example.test/m.mpd");
            throw new Exception("expected a ProtectedContentException");
        }
        catch (ProtectedContentException ex)
        {
            True(ex.Message.Contains("Widevine"), $"named the system: {ex.Message}");
        }
        return Task.CompletedTask;
    }

    // ---- dash --------------------------------------------------------------

    private static Task DashTimeline()
    {
        const string mpd = """
            <?xml version="1.0"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT12S">
              <Period>
                <AdaptationSet mimeType="video/mp4" lang="en">
                  <Representation id="v0" bandwidth="1200000" width="1280" height="720" codecs="avc1.64001f">
                    <SegmentTemplate timescale="1000" initialization="init-$RepresentationID$.mp4"
                                     media="seg-$RepresentationID$-$Number$.m4s" startNumber="1">
                      <SegmentTimeline>
                        <S t="0" d="4000" r="2"/>
                      </SegmentTimeline>
                    </SegmentTemplate>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        var m = DashParser.Parse(mpd, "https://example.test/dash/m.mpd");
        Equal(1, m.Variants.Count, "one representation");

        var segments = m.Variants[0].Segments!;
        Equal(4, segments.Count, "init plus three segments (r=2 means three in total)");
        True(segments[0].IsInitialisation, "init segment first");
        Equal("https://example.test/dash/init-v0.mp4", segments[0].Url, "RepresentationID substituted");
        Equal("https://example.test/dash/seg-v0-1.m4s", segments[1].Url, "first numbered segment");
        Equal("https://example.test/dash/seg-v0-3.m4s", segments[3].Url, "repeat count expanded");
        True(Math.Abs(segments[1].Duration - 4.0) < 0.001, "duration scaled by timescale");
        Equal(720, m.Variants[0].Height ?? 0, "height read");
        return Task.CompletedTask;
    }

    private static Task DashSubstitution()
    {
        Equal("seg-00042.m4s", DashParser.Substitute("seg-$Number%05d$.m4s", "v0", "900", 42, 0),
            "zero padding honoured");
        Equal("v0/900/7.m4s", DashParser.Substitute("$RepresentationID$/$Bandwidth$/$Number$.m4s", "v0", "900", 7, 0),
            "all identifiers substituted");
        Equal("a$b", DashParser.Substitute("a$$b", "v0", "900", 1, 0), "$$ is a literal dollar");
        Equal("t-12000.m4s", DashParser.Substitute("t-$Time$.m4s", "v0", "900", 3, 12000),
            "$Time$ substituted");
        return Task.CompletedTask;
    }

    private static Task IsoDuration()
    {
        True(Math.Abs((DashParser.ParseIsoDuration("PT1H2M3.5S") ?? 0) - 3723.5) < 0.001, "H/M/S");
        True(Math.Abs((DashParser.ParseIsoDuration("PT30S") ?? 0) - 30) < 0.001, "seconds only");
        True(DashParser.ParseIsoDuration("nonsense") is null, "garbage rejected");
        return Task.CompletedTask;
    }

    // ---- selection ---------------------------------------------------------

    private static Task QualityDedup()
    {
        var manifest = new MediaManifest
        {
            SourceUrl = "https://example.test/m.m3u8",
            Kind = ManifestKind.Hls,
            IsMultiVariant = true,
            Variants =
            {
                new MediaVariant { Url = "a", Kind = StreamKind.Video, Height = 1080, Bandwidth = 5_000_000 },
                new MediaVariant { Url = "b", Kind = StreamKind.Video, Height = 1080, Bandwidth = 7_000_000 },
                new MediaVariant { Url = "c", Kind = StreamKind.Video, Height = 720,  Bandwidth = 2_000_000 },
                new MediaVariant { Url = "d", Kind = StreamKind.Video, Height = 360,  Bandwidth = 800_000 },
            }
        };

        var offered = StreamSelector.OfferedQualities(manifest);
        Equal(3, offered.Count, "the duplicate 1080p was folded away");
        Equal("b", offered[0].Url, "and the fatter 1080p rendition won");
        Equal(1080, offered[0].Height ?? 0, "sorted highest first");
        Equal(360, offered[^1].Height ?? 0, "lowest last");
        Equal("1080p", offered[0].QualityLabel, "label reads as a quality");
        return Task.CompletedTask;
    }

    private static Task AudioPairing()
    {
        var manifest = HlsParser.Parse(Master, "https://example.test/master.m3u8");
        var video = manifest.Video.First(v => v.Height == 720);
        var choice = StreamSelector.Pair(manifest, video);

        True(choice.NeedsMux, "video and audio are separate, so a mux is needed");
        Equal("en", choice.Audio!.Language, "the DEFAULT=YES track in the named group was chosen");
        return Task.CompletedTask;
    }

    // ---- end to end --------------------------------------------------------

    private static async Task EndToEndHls()
    {
        var ffmpeg = Ffmpeg.Locate();
        if (ffmpeg is null)
        {
            Console.WriteLine("        (skipped: no ffmpeg on this machine)");
            return;
        }

        var dir = FreshDir("hls-e2e");
        var streamDir = Path.Combine(dir, "stream");
        var outDir = Path.Combine(dir, "out");
        Directory.CreateDirectory(streamDir);
        Directory.CreateDirectory(outDir);

        // Build a genuine 6-second HLS stream: colour bars plus a tone, segmented.
        await Run(ffmpeg, new[]
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc=size=320x240:rate=15:duration=6",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "15",
            "-c:a", "aac", "-shortest",
            "-f", "hls", "-hls_time", "2", "-hls_playlist_type", "vod",
            "-hls_segment_filename", Path.Combine(streamDir, "seg%03d.ts"),
            Path.Combine(streamDir, "index.m3u8")
        });

        True(File.Exists(Path.Combine(streamDir, "index.m3u8")), "the fixture stream was built");
        int segmentCount = Directory.GetFiles(streamDir, "seg*.ts").Length;
        AtLeast(2, segmentCount, "the fixture really is segmented");

        await using var server = new StaticFileServer(dir);
        using var http = new HttpClient();

        var service = new MediaDownloadService(http, concurrency: 4);
        var manifest = await service.InspectAsync(server.BaseUrl + "stream/index.m3u8");
        True(!manifest.IsMultiVariant, "a single media playlist");
        Equal(segmentCount, manifest.Segments.Count, "every segment was seen");

        var result = await service.DownloadAsync(new MediaDownloadRequest
        {
            Url = server.BaseUrl + "stream/index.m3u8",
            SaveFolder = outDir,
            FileName = "clip",
            Container = "mp4"
        });

        True(result.Success, $"download succeeded: {result.Error}");
        True(File.Exists(result.FilePath!), "an output file exists");
        AtLeast(10_000, new FileInfo(result.FilePath!).Length, "and it is not a stub");

        // The real check: does ffprobe agree it is a playable video of the right length?
        var probe = await Capture("ffprobe", new[]
        {
            "-v", "error",
            "-show_entries", "format=duration:stream=codec_type",
            "-of", "default=nw=1", result.FilePath!
        });

        True(probe.Contains("codec_type=video"), $"output has a video stream\n{probe}");
        True(probe.Contains("codec_type=audio"), $"output has an audio stream\n{probe}");

        var durationLine = probe.Split('\n').FirstOrDefault(l => l.StartsWith("duration="));
        True(durationLine is not null, "ffprobe reported a duration");
        double duration = double.Parse(durationLine!.Split('=')[1],
            System.Globalization.CultureInfo.InvariantCulture);
        True(duration > 5 && duration < 7, $"duration is about 6s, got {duration:0.##}s");

        Console.WriteLine(
            $"        ({segmentCount} segments -> {new FileInfo(result.FilePath!).Length:N0} bytes, " +
            $"{duration:0.#}s, video+audio)");

        Directory.Delete(dir, true);
    }

    private static async Task Run(string exe, string[] args)
    {
        var info = new ProcessStartInfo(exe)
        {
            RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        string err = await p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0) throw new Exception($"{exe} failed: {err.Trim()}");
    }

    private static async Task<string> Capture(string exe, string[] args)
    {
        var info = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        string output = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return output;
    }

    // ---- segment downloader -------------------------------------------------

    /// <summary>Serves "seg{n}" as 1 KB of n, with optional delay or failure per segment.</summary>
    private sealed class SegmentHandler : HttpMessageHandler
    {
        public int SlowIndex = -1;
        public TimeSpan SlowFor = TimeSpan.FromMilliseconds(600);
        public int FailIndex = -1;

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            int n = int.Parse(request.RequestUri!.AbsolutePath.TrimStart('/')["seg".Length..]);
            if (n == SlowIndex) await Task.Delay(SlowFor, ct);
            if (n == FailIndex) return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            var body = Enumerable.Repeat((byte)(n % 251), 1024).ToArray();
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        }
    }

    private static List<Sluice.Media.MediaSegment> Segments(int count) =>
        Enumerable.Range(0, count)
            .Select(i => new Sluice.Media.MediaSegment { Url = $"http://segments.test/seg{i}", SequenceNumber = i })
            .ToList();

    private static async Task SlowSegmentDoesNotHang()
    {
        // Segment 0 lags while the rest finish, so the downloader hits its out-of-order
        // window. It used to wait there for ever, because nothing wrote while it waited.
        var dir = FreshDir("media-window");
        var output = Path.Combine(dir, "out.ts");
        using var http = new HttpClient(new SegmentHandler { SlowIndex = 0 });
        var downloader = new Sluice.Media.SegmentDownloader(http, concurrency: 2);

        var work = downloader.DownloadAsync(Segments(40), output);
        var done = await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(15)));
        True(done == work, "finished instead of waiting for ever");
        Equal(40L * 1024, await work, "every segment written");

        var bytes = File.ReadAllBytes(output);
        for (int i = 0; i < 40; i++)
            Equal((byte)(i % 251), bytes[i * 1024], $"segment {i} in its place");
        Directory.Delete(dir, true);
    }

    private static async Task FailedSegmentIsAnError()
    {
        var dir = FreshDir("media-fail");
        var output = Path.Combine(dir, "out.ts");
        using var http = new HttpClient(new SegmentHandler { FailIndex = 5 });
        var downloader = new Sluice.Media.SegmentDownloader(http, concurrency: 3);

        Exception? caught = null;
        try { await downloader.DownloadAsync(Segments(20), output); }
        catch (Exception ex) { caught = ex; }

        True(caught is not null, "the download failed");
        True(caught is not OperationCanceledException,
            $"failure is not dressed up as a pause (got {caught?.GetType().Name})");
        True(caught is HttpRequestException, $"the real error came through (got {caught?.GetType().Name})");
        Directory.Delete(dir, true);
    }
}
