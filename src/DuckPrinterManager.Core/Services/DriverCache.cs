using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace DuckPrinterManager.Core.Services;

/// <summary>
/// Copia locale dei file driver: un task in coda da giorni non deve dipendere da una share o da
/// una chiavetta che nel frattempo non c'e' piu'. Stesso contenuto = stessa cartella (hash).
/// </summary>
public static class DriverCache
{
    private const string Marker = ".duck_complete";

    public static string Fingerprint(string sourceDir)
    {
        using var sha = SHA256.Create();
        var sb = new StringBuilder(Path.GetFullPath(sourceDir).ToLowerInvariant());
        foreach (var f in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            var fi = new FileInfo(f);
            sb.Append('|').Append(Path.GetRelativePath(sourceDir, f).ToLowerInvariant()).Append(':').Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks);
        }
        return Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString())))[..16].ToLowerInvariant();
    }

    public static string Ensure(string sourceDir, string cacheRoot, CancellationToken ct = default)
    {
        if (!Directory.Exists(sourceDir)) throw new DirectoryNotFoundException("Cartella driver non trovata: " + sourceDir);
        if (Path.GetFullPath(sourceDir).StartsWith(Path.GetFullPath(cacheRoot), StringComparison.OrdinalIgnoreCase)) return sourceDir;

        var target = Path.Combine(cacheRoot, Fingerprint(sourceDir));
        var marker = Path.Combine(target, Marker);
        if (File.Exists(marker))
        {
            try { File.SetLastWriteTimeUtc(marker, DateTime.UtcNow); } catch { } // appena richiesta: Prune la lascia
            return target;
        }

        var tmp = target + ".tmp-" + Environment.ProcessId;
        if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        foreach (var f in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var dest = Path.Combine(tmp, Path.GetRelativePath(sourceDir, f));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest, true);
        }
        File.WriteAllText(Path.Combine(tmp, Marker), sourceDir);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        Directory.Move(tmp, target);
        return target;
    }

    /// <summary>Peso di una cartella driver: oltre il mezzo giga di solito contiene altro (interi CD, piu' modelli).</summary>
    public static long SizeOf(string dir) => new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

    public static bool IsCached(string dir, string cacheRoot) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(dir).TrimEnd('\\', '/')), Path.GetFullPath(cacheRoot).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Packing = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Lo zip di un driver in cache, creato una volta sola e condiviso da tutti i PC: con 50 task in
    /// parallelo si comprimeva 50 volte la stessa cartella. Il contenuto della cache non cambia mai.
    /// </summary>
    public static async Task<string> EnsureZipAsync(string cachedDir, CancellationToken ct = default)
    {
        var dir = Path.GetFullPath(cachedDir).TrimEnd('\\', '/');
        var zip = dir + ".zip";
        var gate = Packing.GetOrAdd(zip, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (File.Exists(zip)) return zip;
            var tmp = zip + ".tmp-" + Environment.ProcessId;
            await Task.Run(() =>
            {
                File.Delete(tmp);
                ZipFile.CreateFromDirectory(dir, tmp, CompressionLevel.Fastest, includeBaseDirectory: false);
                File.Move(tmp, zip, true);
            }, CancellationToken.None);
            return zip;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Elimina dalla cache le cartelle che nessun task in elenco usa (anche concluso: si puo' riaprire) e
    /// gli zip che nessun task ancora da eseguire usa. Restano le copie in corso e quelle di quest'ultima ora.
    /// </summary>
    public static int Prune(string cacheRoot, IEnumerable<string> inUse, IEnumerable<string>? pending = null)
    {
        if (!Directory.Exists(cacheRoot)) return 0;
        static HashSet<string> Set(IEnumerable<string> paths) =>
            new(paths.Where(p => !string.IsNullOrEmpty(p)).Select(p => Path.GetFullPath(p).TrimEnd('\\', '/')), StringComparer.OrdinalIgnoreCase);
        var keep = Set(inUse);
        var zips = pending is null ? keep : Set(pending);
        int n = 0;
        foreach (var d in Directory.EnumerateDirectories(cacheRoot))
        {
            if (keep.Contains(Path.GetFullPath(d).TrimEnd('\\', '/'))) continue;
            var marker = Path.Combine(d, Marker);
            var fresh = File.Exists(marker) ? File.GetLastWriteTimeUtc(marker) : Directory.GetLastWriteTimeUtc(d);
            if (fresh > DateTime.UtcNow.AddHours(-1)) continue;
            try { Directory.Delete(d, true); n++; } catch { }
        }
        foreach (var f in Directory.EnumerateFiles(cacheRoot, "*.zip*"))
        {
            var full = Path.GetFullPath(f);
            if (full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && zips.Contains(full[..^4])) continue;
            if (File.GetLastWriteTimeUtc(f) > DateTime.UtcNow.AddHours(-1)) continue;
            try { File.Delete(f); } catch { }
        }
        return n;
    }
}
