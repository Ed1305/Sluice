using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Sluice.Ipc;
using Sluice.Store;
using static Sluice.Engine.Tests.Harness;

namespace Sluice.Engine.Tests;

public static class StoreAndIpcTests
{
    public static async Task RunAllAsync()
    {
        Console.WriteLine();
        Console.WriteLine("store");
        await RunAsync("round-trips a download across a restart", RoundTrip);
        await RunAsync("seeds the built-in categories", SeedsCategories);
        await RunAsync("matches a file to its category by extension", CategoryMatch);
        await RunAsync("survives a corrupt catalog without losing the app", CorruptCatalog);
        await RunAsync("writes atomically, leaving no temp file", AtomicWrite);

        Console.WriteLine();
        Console.WriteLine("queue schedules");
        await RunAsync("runs inside a same-day window", SameDayWindow);
        await RunAsync("runs across a window that crosses midnight", MidnightWindow);
        await RunAsync("an open-ended window has no end", OpenEndedWindow);
        await RunAsync("honours the chosen days", ScheduleDays);
        await RunAsync("seeds the two built-in queues", SeedsQueues);

        Console.WriteLine();
        Console.WriteLine("ipc contract");
        await RunAsync("round-trips a native message", NativeFraming);
        await RunAsync("refuses an oversized native message", OversizedMessage);
        await RunAsync("refuses a non-http url", RejectsNonHttp);
        await RunAsync("accepts the media action", AcceptsMediaAction);
        await RunAsync("refuses an action other than add or media", RejectsOtherActions);
    }

    // ---- store -------------------------------------------------------------

    private static Task RoundTrip()
    {
        var dir = FreshDir("store");
        var path = Path.Combine(dir, "catalog.json");

        using (var store = new JsonDownloadStore(path))
        {
            store.Upsert(new DownloadRecord
            {
                Id = "abc",
                Url = "https://example.test/a.bin",
                FileName = "a.bin",
                SaveFolder = dir,
                TotalBytes = 1000,
                ReceivedBytes = 400,
                Status = DownloadStatus.Paused
            });
            store.SetSetting("theme", "dark");
            store.Flush();
        }

        using (var reopened = new JsonDownloadStore(path))
        {
            var record = reopened.GetDownload("abc");
            True(record is not null, "the download came back");
            Equal("a.bin", record!.FileName, "file name survives");
            Equal(400, record.ReceivedBytes, "progress survives");
            Equal(DownloadStatus.Paused, record.Status, "status survives as a readable name");
            Equal("dark", reopened.GetSetting("theme"), "settings survive");
        }

        True(File.ReadAllText(path).Contains("\"Paused\""),
            "enums are stored as names, so the file stays readable by a human");

        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    private static Task SeedsCategories()
    {
        var dir = FreshDir("store");
        using var store = new JsonDownloadStore(Path.Combine(dir, "catalog.json"));
        var names = store.GetCategories().Select(c => c.Name).ToList();
        True(names.Contains("Video"), "Video seeded");
        True(names.Contains("Documents"), "Documents seeded");
        True(store.GetCategories().All(c => c.IsBuiltIn), "seeded ones are marked built-in");
        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    private static Task CategoryMatch()
    {
        var dir = FreshDir("store");
        using var store = new JsonDownloadStore(Path.Combine(dir, "catalog.json"));
        Equal("Video", store.CategoryFor("holiday.MP4")?.Name, "extension match is case-insensitive");
        Equal("Documents", store.CategoryFor("report.pdf")?.Name, "pdf lands in Documents");
        True(store.CategoryFor("mystery.qqq") is null, "an unknown extension matches nothing");
        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    private static Task CorruptCatalog()
    {
        var dir = FreshDir("store");
        var path = Path.Combine(dir, "catalog.json");
        File.WriteAllText(path, "{ this is not json at all ");

        using var store = new JsonDownloadStore(path);
        Equal(0, store.GetDownloads().Count, "started clean rather than crashing");
        AtLeast(1, store.GetCategories().Count, "re-seeded the categories");
        AtLeast(1, Directory.GetFiles(dir, "*.corrupt-*").Length,
            "the bad file was kept for inspection, not silently destroyed");

        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    private static Task AtomicWrite()
    {
        var dir = FreshDir("store");
        var path = Path.Combine(dir, "catalog.json");
        using (var store = new JsonDownloadStore(path))
        {
            store.Upsert(new DownloadRecord { Id = "x", Url = "https://e.test/f", FileName = "f" });
            store.Flush();
        }
        Equal(0, Directory.GetFiles(dir, "*.tmp").Length, "no temp file left behind");
        True(File.Exists(path), "catalog written");
        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    // ---- queue schedules ---------------------------------------------------

    private static Task SameDayWindow()
    {
        var s = new QueueSchedule
        {
            StartEnabled = true, StartTime = new TimeSpan(2, 0, 0),
            StopEnabled = true, StopTime = new TimeSpan(6, 0, 0)
        };
        True(!s.IsWithinWindow(new TimeSpan(1, 59, 0)), "before the start");
        True(s.IsWithinWindow(new TimeSpan(2, 0, 0)), "at the start");
        True(s.IsWithinWindow(new TimeSpan(4, 30, 0)), "inside");
        True(!s.IsWithinWindow(new TimeSpan(6, 0, 0)), "at the stop it is already over");
        True(!s.IsWithinWindow(new TimeSpan(23, 0, 0)), "well outside");
        return Task.CompletedTask;
    }

    private static Task MidnightWindow()
    {
        // 23:00 -> 06:00 is the normal shape for an overnight queue, and the one that a
        // naive start <= now < stop comparison gets wrong every time.
        var s = new QueueSchedule
        {
            StartEnabled = true, StartTime = new TimeSpan(23, 0, 0),
            StopEnabled = true, StopTime = new TimeSpan(6, 0, 0)
        };
        True(s.IsWithinWindow(new TimeSpan(23, 30, 0)), "late evening is inside");
        True(s.IsWithinWindow(new TimeSpan(0, 10, 0)), "just after midnight is still inside");
        True(s.IsWithinWindow(new TimeSpan(5, 59, 0)), "just before the stop");
        True(!s.IsWithinWindow(new TimeSpan(6, 1, 0)), "after the stop");
        True(!s.IsWithinWindow(new TimeSpan(12, 0, 0)), "midday is outside");
        return Task.CompletedTask;
    }

    private static Task OpenEndedWindow()
    {
        var s = new QueueSchedule
        {
            StartEnabled = true, StartTime = new TimeSpan(14, 0, 0), StopEnabled = false
        };
        True(!s.IsWithinWindow(new TimeSpan(13, 0, 0)), "before the start");
        True(s.IsWithinWindow(new TimeSpan(14, 0, 0)), "from the start");
        True(s.IsWithinWindow(new TimeSpan(23, 59, 0)), "and on to the end of the day");

        var off = new QueueSchedule { StartEnabled = false };
        True(!off.IsWithinWindow(new TimeSpan(14, 0, 0)), "a disabled schedule never runs");
        return Task.CompletedTask;
    }

    private static Task ScheduleDays()
    {
        var s = new QueueSchedule { Days = { DayOfWeek.Saturday, DayOfWeek.Sunday } };
        True(s.RunsOn(DayOfWeek.Saturday), "selected day");
        True(!s.RunsOn(DayOfWeek.Wednesday), "unselected day");

        var every = new QueueSchedule();
        True(every.RunsOn(DayOfWeek.Wednesday), "an empty day list means every day");
        return Task.CompletedTask;
    }

    private static Task SeedsQueues()
    {
        var dir = FreshDir("queues");
        using var store = new JsonDownloadStore(Path.Combine(dir, "catalog.json"));
        var queues = store.GetQueues();
        Equal(2, queues.Count, "two built-in queues");
        True(queues.Any(q => q.Kind == QueueKind.Download), "a download queue");
        True(queues.Any(q => q.Kind == QueueKind.Synchronisation), "a synchronisation queue");
        True(queues.All(q => q.IsBuiltIn), "both marked built-in");

        store.RemoveQueue(queues[0].Id);
        Equal(2, store.GetQueues().Count, "a built-in queue cannot be removed");
        Directory.Delete(dir, true);
        return Task.CompletedTask;
    }

    // ---- ipc ---------------------------------------------------------------

    private static async Task NativeFraming()
    {
        var message = new AddDownloadMessage
        {
            Url = "https://example.test/big.zip",
            Referrer = "https://example.test/page",
            FileName = "big.zip"
        };

        using var buffer = new MemoryStream();
        await NativeMessaging.WriteMessageAsync(buffer, message);
        buffer.Position = 0;

        var raw = await NativeMessaging.ReadMessageAsync(buffer);
        True(raw is not null, "a framed message reads back");
        var decoded = JsonSerializer.Deserialize<AddDownloadMessage>(raw!);
        Equal("https://example.test/big.zip", decoded!.Url, "url survives the wire format");
        Equal("big.zip", decoded.FileName, "file name survives");
        True(decoded.IsValid(out _), "and it validates");
    }

    private static async Task OversizedMessage()
    {
        using var buffer = new MemoryStream();
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, NativeMessaging.MaxMessageBytes + 1);
        buffer.Write(header);
        buffer.Position = 0;

        try
        {
            await NativeMessaging.ReadMessageAsync(buffer);
            throw new Exception("expected an oversized message to be refused");
        }
        catch (InvalidDataException)
        {
            // correct: a browser-facing process must not allocate whatever it is told to
        }
    }

    private static Task RejectsNonHttp()
    {
        var message = new AddDownloadMessage { Url = "file:///C:/Windows/System32/config/SAM" };
        True(!message.IsValid(out string reason), "file:// is refused");
        True(reason.Contains("http"), $"and says why: {reason}");

        True(!new AddDownloadMessage { Url = "not a url" }.IsValid(out _), "garbage is refused");
        return Task.CompletedTask;
    }

    private static Task AcceptsMediaAction()
    {
        var message = new AddDownloadMessage
        {
            Action = "media",
            Url = "https://example.test/stream/master.m3u8",
            Title = "Some video",
            StreamKind = "hls"
        };
        True(message.IsValid(out _), "a detected stream is accepted");
        True(message.IsMedia, "and is flagged as media");
        return Task.CompletedTask;
    }

    private static Task RejectsOtherActions()
    {
        var message = new AddDownloadMessage
        {
            Action = "run",
            Url = "https://example.test/a.exe"
        };
        True(!message.IsValid(out string reason), "an action other than add or media is refused");
        True(reason.Contains("add"), $"and says why: {reason}");
        return Task.CompletedTask;
    }
}
