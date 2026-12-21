using System.Diagnostics;
using Sluice.Ipc;
using Sluice.Media;
using static Sluice.Engine.Tests.Harness;

namespace Sluice.Engine.Tests;

/// <summary>
/// Garden's next try handed Sluice ".../a0/playlist.m3u8": the sound playlist of a player
/// that loads picture (v1) and sound (a0) separately and never a master. The download
/// ended "Error, 0 B" with no reason shown. These cover finding and joining both tracks.
/// </summary>
public static class SplitTrackTests
{
    public static async Task RunAllAsync()
    {
        Console.WriteLine();
        Console.WriteLine("separate picture and sound playlists");
        await RunAsync("tells picture from sound in TS segments", SniffsTs);
        await RunAsync("tells picture from sound in an fMP4 init segment", SniffsMp4);
        await RunAsync("tells packed audio and folder names apart", SniffsAudioAndNames);
        await RunAsync("the contract accepts only http(s) companion playlists", ContractCompanions);
        await RunAsync("sound playlist plus its picture companion downloads both", JoinsSplitTracks);
        await RunAsync("sound playlist alone is refused with the reason", SoundOnlyIsExplained);
    }

    private static byte[] TsWithPes(params byte[] streamIds)
    {
        var data = new byte[188 * (streamIds.Length + 1)];
        for (int i = 0; i < streamIds.Length + 1; i++)
        {
            int p = i * 188;
            data[p] = 0x47;
            if (i == streamIds.Length) { data[p + 3] = 0x10; continue; }
            data[p + 1] = 0x40;                 // payload unit start
            data[p + 3] = 0x10;                 // payload only
            data[p + 4] = 0; data[p + 5] = 0; data[p + 6] = 1; data[p + 7] = streamIds[i];
        }
        return data;
    }

    private static Task SniffsTs()
    {
        Equal(TrackKind.Audio, TrackSniffer.Classify(TsWithPes(0xC0)), "audio PES only");
        Equal(TrackKind.Video, TrackSniffer.Classify(TsWithPes(0xE0)), "video PES only");
        Equal(TrackKind.VideoAndAudio, TrackSniffer.Classify(TsWithPes(0xE0, 0xC0)), "both");
        return Task.CompletedTask;
    }

    private static byte[] Hdlr(string handler)
    {
        var box = new List<byte>();
        box.AddRange(new byte[] { 0, 0, 0, 33 });
        box.AddRange("hdlr"u8.ToArray());
        box.AddRange(new byte[8]);              // version/flags, pre_defined
        box.AddRange(System.Text.Encoding.ASCII.GetBytes(handler));
        box.AddRange(new byte[13]);
        return box.ToArray();
    }

    private static Task SniffsMp4()
    {
        var init = new byte[] { 0, 0, 0, 16 }.Concat("ftyp"u8.ToArray()).Concat(new byte[8]).Concat(Hdlr("soun")).ToArray();
        Equal(TrackKind.Audio, TrackSniffer.Classify(init), "a sound handler");
        var both = init.Concat(Hdlr("vide")).ToArray();
        Equal(TrackKind.VideoAndAudio, TrackSniffer.Classify(both), "picture and sound handlers");
        return Task.CompletedTask;
    }

    private static Task SniffsAudioAndNames()
    {
        Equal(TrackKind.Audio, TrackSniffer.Classify("ID3\u0004\0\0\0\0\0\0"u8.ToArray()), "an ID3-tagged packed audio segment");
        Equal(TrackKind.Audio, TrackSniffer.FromUrl("https://x.example/hls/1/a0/playlist.m3u8"), "/a0/ is sound");
        Equal(TrackKind.Video, TrackSniffer.FromUrl("https://x.example/hls/1/v1/playlist.m3u8"), "/v1/ is picture");
        Equal(TrackKind.Unknown, TrackSniffer.FromUrl("https://x.example/hls/1/playlist.m3u8"), "nothing to go on");
        return Task.CompletedTask;
    }

    private static Task ContractCompanions()
    {
        var ok = new AddDownloadMessage
        {
            Action = "media", Url = "https://cdn.example/a0/p.m3u8",
            Companions = new() { "https://cdn.example/v1/p.m3u8" }
        };
        True(ok.IsValid(out var why), $"an http companion passes ({why})");
        var bad = new AddDownloadMessage
        {
            Action = "media", Url = "https://cdn.example/a0/p.m3u8",
            Companions = new() { "file:///C:/Windows/win.ini" }
        };
        True(!bad.IsValid(out _), "a file: companion is refused");
        return Task.CompletedTask;
    }

    /// <summary>A 6-second clip as two media playlists, picture in v1 and sound in a0, no master.</summary>
    private static async Task<(string Dir, string Ffmpeg)?> BuildSplitStream(string label)
    {
        var ffmpeg = Ffmpeg.Locate();
        if (ffmpeg is null)
        {
            Console.WriteLine("        (skipped: no ffmpeg on this machine)");
            return null;
        }
        var dir = FreshDir(label);
        foreach (var track in new[] { "v1", "a0" })
            Directory.CreateDirectory(Path.Combine(dir, "hls", track));

        await Run(ffmpeg,
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "testsrc=size=320x240:rate=15:duration=6",
            "-c:v", "libx264", "-preset", "ultrafast", "-g", "15", "-an",
            "-f", "hls", "-hls_time", "2", "-hls_playlist_type", "vod",
            "-hls_segment_filename", Path.Combine(dir, "hls", "v1", "seg%03d.ts"),
            Path.Combine(dir, "hls", "v1", "playlist.m3u8"));
        await Run(ffmpeg,
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "sine=frequency=440:duration=6",
            "-c:a", "aac", "-vn",
            "-f", "hls", "-hls_time", "2", "-hls_playlist_type", "vod",
            "-hls_segment_filename", Path.Combine(dir, "hls", "a0", "seg%03d.ts"),
            Path.Combine(dir, "hls", "a0", "playlist.m3u8"));
        return (dir, ffmpeg);
    }

    private static async Task JoinsSplitTracks()
    {
        if (await BuildSplitStream("split-tracks") is not var (dir, ffmpeg)) return;
        await using var server = new StaticFileServer(dir);
        using var http = new HttpClient();
        var service = new MediaDownloadService(http, 4);

        string sound = server.BaseUrl + "hls/a0/playlist.m3u8";
        string picture = server.BaseUrl + "hls/v1/playlist.m3u8";

        var manifest = await service.InspectAsync(sound, null, new[] { picture });
        var offered = StreamSelector.OfferedQualities(manifest);
        Equal(1, offered.Count, "one video to offer");
        Equal(picture, offered[0].Url, "and it is the picture playlist");
        True(StreamSelector.Pair(manifest, offered[0]).NeedsMux, "joined with the sound");

        var result = await service.DownloadAsync(new MediaDownloadRequest
        {
            Url = sound,
            Companions = new[] { picture },
            SaveFolder = Path.Combine(dir, "out"),
            FileName = "film",
            Container = "mp4"
        });
        True(result.Success, $"download succeeded: {result.Error}");
        var kinds = await Ffmpeg.StreamKindsAsync(ffmpeg, result.FilePath!);
        True(kinds.Contains("video") && kinds.Contains("audio"),
            $"the film has picture and sound ({string.Join(",", kinds)})");
        Directory.Delete(dir, true);
    }

    private static async Task SoundOnlyIsExplained()
    {
        if (await BuildSplitStream("split-sound-only") is not var (dir, _)) return;
        await using var server = new StaticFileServer(dir);
        using var http = new HttpClient();

        var result = await new MediaDownloadService(http, 4).DownloadAsync(new MediaDownloadRequest
        {
            Url = server.BaseUrl + "hls/a0/playlist.m3u8",
            SaveFolder = Path.Combine(dir, "out"),
            FileName = "film",
            Container = "mp4"
        });
        True(!result.Success, "nothing pretends to have worked");
        Equal(StreamAssembler.SoundOnlyMessage, result.Error, "the reason is said in words");
        True(!Directory.Exists(Path.Combine(dir, "out")) ||
             Directory.GetFiles(Path.Combine(dir, "out")).Length == 0, "no half file is left behind");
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
