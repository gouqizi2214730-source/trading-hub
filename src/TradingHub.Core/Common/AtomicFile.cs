using System.Text;

namespace TradingHub.Common;

/// <summary>
/// Atomic file write helpers using unique per-write temp files and overwrite-move semantics
/// to avoid mid-write truncation and concurrent temp-file collisions.
/// </summary>
public static class AtomicFile
{
    public static string TempPath(string path) =>
        $"{path}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";

    public static void WriteAllText(string path, string content, bool keepBackup = false) =>
        WriteAllBytes(path, Encoding.UTF8.GetBytes(content), keepBackup);

    public static void WriteAllBytes(string path, byte[] bytes, bool keepBackup = false)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = TempPath(path);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.WriteThrough))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(flushToDisk: true);
            }

            if (keepBackup && File.Exists(path))
            {
                try { File.Copy(path, path + ".bak", overwrite: true); }
                catch { /* best effort backup */ }
            }

            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); }
            catch { /* ignore cleanup errors */ }
            throw;
        }
    }

    private static bool IsUsableText(string? text) =>
        !string.IsNullOrWhiteSpace(text) && text.IndexOf('\0') < 0;

    public static string? ReadAllTextWithBackup(string path)
    {
        if (File.Exists(path))
        {
            try
            {
                var text = File.ReadAllText(path);
                if (IsUsableText(text)) return text;
            }
            catch
            {
                // fall through to backup
            }
        }

        var bak = path + ".bak";
        if (File.Exists(bak))
        {
            try
            {
                var text = File.ReadAllText(bak);
                if (IsUsableText(text)) return text;
            }
            catch
            {
                // ignore
            }
        }

        return null;
    }

    /// <summary>
    /// Reads and parses <paramref name="path"/>; if missing, blank, NUL-corrupted, or unparseable,
    /// falls back to <c>path + ".bak"</c>.
    /// </summary>
    public static T? TryReadWithBackup<T>(string path, Func<string, T?> parse)
    {
        if (File.Exists(path))
        {
            try
            {
                var text = File.ReadAllText(path);
                if (IsUsableText(text))
                {
                    var parsed = parse(text);
                    if (parsed != null) return parsed;
                }
            }
            catch
            {
                // fall through to backup
            }
        }

        var bak = path + ".bak";
        if (File.Exists(bak))
        {
            try
            {
                var text = File.ReadAllText(bak);
                if (IsUsableText(text))
                {
                    var parsed = parse(text);
                    if (parsed != null) return parsed;
                }
            }
            catch
            {
                // ignore
            }
        }

        return default;
    }
}
