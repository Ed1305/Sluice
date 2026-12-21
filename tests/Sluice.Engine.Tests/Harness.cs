using System.Diagnostics;
using System.Security.Cryptography;

namespace Sluice.Engine.Tests;

/// <summary>
/// A deliberately tiny test runner. The engine has no package references on purpose, and
/// neither does its test suite, so the whole thing compiles and runs with no network.
/// </summary>
public static class Harness
{
    private static int _passed, _failed;
    private static readonly List<string> _failures = new();

    public static async Task RunAsync(string name, Func<Task> body)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            await body();
            _passed++;
            Console.WriteLine($"  PASS  {name}  ({sw.ElapsedMilliseconds} ms)");
        }
        catch (Exception ex)
        {
            _failed++;
            _failures.Add($"{name}: {ex.Message}");
            Console.WriteLine($"  FAIL  {name}  ({sw.ElapsedMilliseconds} ms)");
            Console.WriteLine($"        {ex.Message}");
            if (ex.StackTrace is { } st)
                Console.WriteLine("        " + st.Split('\n').FirstOrDefault()?.Trim());
        }
    }

    public static int Summarise()
    {
        Console.WriteLine();
        Console.WriteLine($"  {_passed} passed, {_failed} failed");
        if (_failed > 0)
        {
            Console.WriteLine();
            foreach (var f in _failures) Console.WriteLine($"  - {f}");
        }
        return _failed == 0 ? 0 : 1;
    }

    // ---- assertions --------------------------------------------------------

    public static void True(bool condition, string because)
    {
        if (!condition) throw new Exception($"expected true: {because}");
    }

    public static void Equal<T>(T expected, T actual, string because)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"expected {expected}, got {actual} — {because}");
    }

    public static void AtLeast(long min, long actual, string because)
    {
        if (actual < min) throw new Exception($"expected >= {min}, got {actual} — {because}");
    }

    public static void AtMost(long max, long actual, string because)
    {
        if (actual > max) throw new Exception($"expected <= {max}, got {actual} — {because}");
    }

    public static void SameBytes(byte[] expected, string actualPath, string because)
    {
        True(File.Exists(actualPath), $"{actualPath} exists — {because}");
        var actual = File.ReadAllBytes(actualPath);
        if (expected.Length != actual.Length)
            throw new Exception(
                $"length {actual.Length} != expected {expected.Length} — {because}");
        var a = Convert.ToHexString(SHA256.HashData(expected));
        var b = Convert.ToHexString(SHA256.HashData(actual));
        if (a != b) throw new Exception($"content hash mismatch — {because}");
    }

    // ---- fixtures ----------------------------------------------------------

    public static byte[] Payload(int bytes, int seed = 1234)
    {
        var data = new byte[bytes];
        new Random(seed).NextBytes(data);
        return data;
    }

    public static string FreshDir(string label)
    {
        var dir = Path.Combine(
            Path.GetTempPath(), "sluice-tests", $"{label}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }
}
