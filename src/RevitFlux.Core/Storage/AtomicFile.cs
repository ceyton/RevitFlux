using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace RevitFlux.Core.Storage;

/// <summary>
/// Small JSON files shared by several Revit processes: whole-file replacement through a temp
/// file (a crash leaves the old or the new file, never half of one), the previous version kept as
/// <c>.bak</c>, a machine-wide lock per file for read-modify-write, and recovery from a damaged
/// file: it is moved aside (<c>.corrupt-*</c>, never deleted) and the backup is used instead.
/// </summary>
public static class AtomicFile
{
    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);

    /// <summary>Reads <paramref name="path"/>; a damaged file is set aside and the backup read.
    /// <paramref name="problem"/> says what happened, null when all was well.</summary>
    public static T? Read<T>(string path, out string? problem) where T : class
    {
        problem = null;
        if (!File.Exists(path))
        {
            // A crash between moving the old file to .bak and the new one in place.
            var bak = path + ".bak";
            if (!File.Exists(bak)) return null;
            var restored = TryParse<T>(bak);
            if (restored != null) problem = "The file was missing; its backup was used.";
            return restored;
        }
        var value = TryParse<T>(path);
        if (value != null) return value;
        var aside = SetAside(path);
        var fromBackup = File.Exists(path + ".bak") ? TryParse<T>(path + ".bak") : null;
        problem = fromBackup != null
            ? $"The file was damaged and was moved to {Path.GetFileName(aside)}; the previous version was used."
            : $"The file was damaged and was moved to {Path.GetFileName(aside)}; nothing could be recovered.";
        return fromBackup;
    }

    public static T? Read<T>(string path) where T : class => Read<T>(path, out _);

    /// <summary>Replaces the file with <paramref name="value"/> under the file's lock.</summary>
    public static void Write(string path, object value, Formatting formatting = Formatting.Indented) =>
        WithLock(path, () => WriteUnlocked(path, JsonConvert.SerializeObject(value, formatting)));

    /// <summary>Read, change and write as one step: another Revit writing the same file waits,
    /// so neither loses the other's change. <paramref name="change"/> gets null for a new file.</summary>
    public static T Update<T>(string path, Func<T?, T> change, Formatting formatting = Formatting.Indented) where T : class
    {
        T result = null!;
        WithLock(path, () =>
        {
            result = change(Read<T>(path));
            WriteUnlocked(path, JsonConvert.SerializeObject(result, formatting));
        });
        return result;
    }

    /// <summary>Moves a file whose name is made from a key that changed (an unsaved model that was
    /// saved). Never overwrites: returns false when there is nothing to move or the new one exists.</summary>
    public static bool Rekey<T>(string from, string to, Action<T> change) where T : class
    {
        if (!File.Exists(from) || File.Exists(to)) return false;
        var value = Read<T>(from);
        if (value == null) return false;
        change(value);
        Write(to, value);
        File.Delete(from);
        if (File.Exists(from + ".bak")) File.Delete(from + ".bak");
        return true;
    }

    /// <summary>Text files (standards, graphs) written whole, with the same guarantees.</summary>
    public static void WriteText(string path, string text) => WithLock(path, () => WriteUnlocked(path, text));

    public static void WriteBytes(string path, byte[] bytes) => WithLock(path, () => WriteUnlocked(path, bytes));

    public static void WithLock(string path, Action action)
    {
        using var mutex = new Mutex(false, MutexName(path));
        var owned = false;
        try
        {
            try { owned = mutex.WaitOne(LockWait); }
            catch (AbandonedMutexException) { owned = true; } // the holder died: the file itself is whole
            if (!owned) throw new IOException($"{Path.GetFileName(path)} is busy in another Revit. Try again.");
            action();
        }
        finally
        {
            if (owned) mutex.ReleaseMutex();
        }
    }

    private static void WriteUnlocked(string path, string text) => WriteUnlocked(path, Utf8.GetBytes(text));

    private static void WriteUnlocked(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp");
        File.WriteAllBytes(temp, bytes);
        try
        {
            // A reader (or a virus scanner) may hold the file for a moment: try again briefly.
            Retry(() =>
            {
                if (File.Exists(path)) File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
                else File.Move(temp, path);
            });
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>Null only when the content is damaged. A file that is busy is read again, and an
    /// IOException that persists is thrown: a busy file is never mistaken for a damaged one.</summary>
    private static T? TryParse<T>(string path) where T : class
    {
        string text = "";
        Retry(() => text = File.ReadAllText(path));
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonConvert.DeserializeObject<T>(text); }
        catch (JsonException) { return null; }
    }

    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (IOException) when (attempt < 12) { Thread.Sleep(15 * attempt); }
            catch (UnauthorizedAccessException) when (attempt < 12) { Thread.Sleep(15 * attempt); }
        }
    }

    private static string SetAside(string path)
    {
        var aside = path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 4);
        try { File.Move(path, aside); }
        catch (IOException) { /* another Revit set it aside first */ }
        return aside;
    }

    private static string MutexName(string path)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToLowerInvariant()));
        return "Local\\RevitFlux.File." + string.Concat(hash.Take(10).Select(b => b.ToString("x2")));
    }
}
