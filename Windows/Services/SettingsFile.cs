using System.IO;
using System.Text.Json;

namespace Kright.Services;

/// <summary>JSON file that survives a power cut in the middle of a write: the new text
/// goes to a temporary file first and replaces the old one in a single step, and the
/// previous version stays next to it as .bak. Without this a half-written file reads as
/// "no settings", and the next save wipes the personal dictionary.</summary>
public static class SettingsFile
{
    private static readonly object Lock = new();

    /// <summary>The file, or its backup if the file is missing or damaged; null if neither reads.</summary>
    public static T? Read<T>(string path) where T : class
    {
        if (TryRead<T>(path) is { } ok) return ok;
        // Keep the damaged file for a look; the next save would overwrite it.
        try { if (File.Exists(path)) File.Copy(path, path + ".broken", overwrite: true); }
        catch { }
        return TryRead<T>(path + ".bak");
    }

    private static T? TryRead<T>(string path) where T : class
    {
        for (int i = 0; ; i++)
        {
            try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null; }
            // Held by an antivirus or a backup tool at this moment: that is not a damaged file,
            // and starting with empty settings would cost the user the dictionary.
            catch (IOException) when (i < 20) { Thread.Sleep(50); }
            catch { return null; }
        }
    }

    public static void Write<T>(string path, T value)
    {
        lock (Lock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string tmp = path + ".tmp";
            using (var s = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(s, value, new JsonSerializerOptions { WriteIndented = true });
                s.Flush(flushToDisk: true);
            }
            // A damaged file must not push a good backup out.
            if (File.Exists(path) && TryRead<object>(path) != null)
            {
                try { File.Replace(tmp, path, path + ".bak"); return; }
                catch (IOException) { } // some synced or network folders can't do it
            }
            if (File.Exists(tmp)) File.Move(tmp, path, overwrite: true);
        }
    }
}
