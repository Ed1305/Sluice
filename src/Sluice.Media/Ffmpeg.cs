using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Sluice.Media;

/// <summary>
/// Finds ffmpeg, and fetches it on first use if the machine has none.
///
/// ffmpeg is not bundled. It is invoked as a separate process and only ever with -c copy,
/// so streams are remuxed rather than re-encoded: no transcoding, and none of the codec
/// licensing questions that bundling an encoder would raise.
/// </summary>
public static class Ffmpeg
{
    private const string WindowsBuild =
        "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";

    public static string ExecutableName =>
        RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "ffmpeg.exe" : "ffmpeg";

    public static string PrivateDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Sluice", "ffmpeg");

    /// <summary>Returns the path to a usable ffmpeg, or null if there is none yet.</summary>
    public static string? Locate()
    {
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, ExecutableName),
            Path.Combine(PrivateDirectory, ExecutableName),
            Path.Combine(PrivateDirectory, "bin", ExecutableName)
        };

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try { candidates.Add(Path.Combine(dir.Trim(), ExecutableName)); } catch { }
        }

        foreach (var candidate in candidates)
        {
            try { if (File.Exists(candidate)) return candidate; } catch { }
        }
        return null;
    }

    /// <summary>
    /// Download a Windows ffmpeg build into the app's own folder. Only called when the user
    /// has agreed to it -- nothing is fetched behind their back.
    /// </summary>
    public static async Task<string> AcquireAsync(
        HttpClient http, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        if (Locate() is { } existing) return existing;

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            throw new PlatformNotSupportedException(
                "Automatic ffmpeg download is only wired up for Windows. Install ffmpeg from " +
                "your package manager and make sure it is on PATH.");

        Directory.CreateDirectory(PrivateDirectory);
        string zipPath = Path.Combine(PrivateDirectory, "ffmpeg.zip");

        progress?.Report("Downloading ffmpeg…");
        using (var response = await http
            .GetAsync(WindowsBuild, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false))
        {
            response.EnsureSuccessStatusCode();
            await using var file = File.Create(zipPath);
            await response.Content.CopyToAsync(file, ct).ConfigureAwait(false);
        }

        progress?.Report("Extracting ffmpeg…");
        using (var archive = ZipFile.OpenRead(zipPath))
        {
            // The build nests everything under a versioned folder; pull out just the binary.
            var entry = archive.Entries.FirstOrDefault(e =>
                e.Name.Equals(ExecutableName, StringComparison.OrdinalIgnoreCase));

            if (entry is null)
                throw new InvalidDataException("That ffmpeg archive did not contain ffmpeg.exe.");

            entry.ExtractToFile(Path.Combine(PrivateDirectory, ExecutableName), overwrite: true);
        }

        try { File.Delete(zipPath); } catch { }

        return Locate()
            ?? throw new InvalidOperationException("ffmpeg was extracted but still cannot be found.");
    }

    /// <summary>
    /// Mux a video track and an audio track into one container, copying both streams.
    /// </summary>
    public static Task MuxAsync(
        string ffmpegPath, string videoPath, string? audioPath, string outputPath,
        CancellationToken ct = default)
    {
        // Look further into the file than ffmpeg's default before deciding what streams it
        // holds: some streams carry only sound for the first seconds, and a video track found
        // late is otherwise dropped, leaving a file that plays sound with no picture.
        var args = new List<string>
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-analyzeduration", "60M", "-probesize", "100M",
            "-i", videoPath
        };
        if (audioPath is { Length: > 0 })
        {
            args.AddRange(new[] { "-analyzeduration", "60M", "-probesize", "100M", "-i", audioPath });
        }

        args.AddRange(new[] { "-c", "copy" });
        if (audioPath is { Length: > 0 })
            args.AddRange(new[] { "-map", "0:v:0", "-map", "1:a:0" });
        else
            // Keep the picture and the sound explicitly, rather than ffmpeg's one-of-each guess.
            args.AddRange(new[] { "-map", "0:v:0?", "-map", "0:a:0?" });

        if (outputPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            // Moves the index to the front so the file is seekable while still copying.
            args.AddRange(new[] { "-movflags", "+faststart" });
            // MPEG-TS audio needs this to land in MP4 cleanly.
            args.AddRange(new[] { "-bsf:a", "aac_adtstoasc" });
        }

        args.Add(outputPath);
        return RunAsync(ffmpegPath, args, ct);
    }

    /// <summary>Remux a single already-concatenated file into its final container.</summary>
    public static Task RemuxAsync(
        string ffmpegPath, string inputPath, string outputPath, CancellationToken ct = default)
        => MuxAsync(ffmpegPath, inputPath, null, outputPath, ct);

    /// <summary>
    /// The kinds of stream a file holds ("video", "audio", ...), read from ffmpeg's own
    /// description of its input. ffprobe is not used because Sluice only fetches ffmpeg.
    /// </summary>
    public static async Task<IReadOnlyList<string>> StreamKindsAsync(
        string ffmpegPath, string path, CancellationToken ct = default)
    {
        var info = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in new[] { "-hide_banner", "-i", path }) info.ArgumentList.Add(a);

        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("Could not start ffmpeg.");
        var stderr = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        return ParseStreamKinds(stderr);
    }

    /// <summary>"Stream #0:0[0x100]: Video: h264 ..." becomes "video".</summary>
    internal static IReadOnlyList<string> ParseStreamKinds(string ffmpegOutput)
    {
        var kinds = new List<string>();
        foreach (var raw in ffmpegOutput.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("Stream #", StringComparison.Ordinal)) continue;
            var match = System.Text.RegularExpressions.Regex.Match(line, @": (Video|Audio|Subtitle|Data|Attachment):");
            if (match.Success) kinds.Add(match.Groups[1].Value.ToLowerInvariant());
        }
        return kinds;
    }

    private static async Task RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var info = new ProcessStartInfo(exe)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) info.ArgumentList.Add(a);

        using var process = new Process { StartInfo = info };
        if (!process.Start()) throw new InvalidOperationException("Could not start ffmpeg.");

        var stderr = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            var detail = stderr.Trim();
            if (detail.Length > 600) detail = detail[..600] + "…";
            throw new InvalidOperationException(
                $"ffmpeg failed (exit {process.ExitCode}): {detail}");
        }
    }
}
