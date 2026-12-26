using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DuckPrinterManager.Core.Services;

public sealed record UpdateInfo(Version Version, string Notes, string PageUrl, string ExeUrl, long Size, string Sha256);

public sealed class UpdateException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Aggiornamento dell'eseguibile portabile dalle release di GitHub:
///   Check   : ultima release pubblicata; propone solo versioni piu' recenti di quella in uso
///   Download: in %APPDATA%\duck\DuckPrinter\tmp, accettato solo se l'SHA-256 coincide
///   Stage   : copia accanto all'eseguibile (.new): qui emergono permessi e spazio mancanti
///   Commit  : exe -> .old, .new -> exe. Windows permette di rinominare un exe in uso, non di
///             sovrascriverlo; se il secondo passo fallisce si rimette al suo posto il vecchio.
/// L'SHA-256 pubblicato con la release protegge da download incompleti o alterati lungo la strada;
/// l'origine e' garantita da HTTPS verso GitHub (l'eseguibile non ha una firma Authenticode).
/// </summary>
public sealed class UpdateService : IDisposable
{
    public const string LatestUrl = "https://api.github.com/repos/Zaick99/DuckPrinter/releases/latest";
    public const string ReleasesPage = "https://github.com/Zaick99/DuckPrinter/releases";
    private const string ExeAsset = "DuckPrinterManager.exe";
    private const string SumsAsset = "SHA256SUMS.txt";
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    private readonly HttpClient _http;
    private readonly string _latestUrl;

    public UpdateService(string latestUrl = LatestUrl)
    {
        _latestUrl = latestUrl;
        // proxy aziendali: quello di Windows, con le credenziali dell'utente collegato
        _http = new HttpClient(new HttpClientHandler { DefaultProxyCredentials = CredentialCache.DefaultCredentials })
        {
            Timeout = Timeout.InfiniteTimeSpan, // ogni operazione ha il suo limite
        };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DuckPrinter", "2"));
    }

    /// <summary>La release piu' recente se e' successiva a <paramref name="current"/>, altrimenti null.</summary>
    public async Task<UpdateInfo?> CheckAsync(Version current, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _latestUrl);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var res = await _http.SendAsync(req, cts.Token);
            if (res.StatusCode == HttpStatusCode.NotFound) return null; // nessuna release pubblicata
            if (res.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new UpdateException("GitHub ha rifiutato la richiesta (limite orario o proxy): riprova piu' tardi");
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(cts.Token));
            var r = doc.RootElement;

            var version = ParseVersion(r.GetProperty("tag_name").GetString());
            if (version is null || version <= Normalize(current)) return null;

            string? exeUrl = null, sumsUrl = null, digest = null;
            long size = 0;
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                var url = a.GetProperty("browser_download_url").GetString();
                switch (a.GetProperty("name").GetString())
                {
                    case ExeAsset:
                        exeUrl = url;
                        size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                        if (a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String) digest = d.GetString();
                        break;
                    case SumsAsset: sumsUrl = url; break;
                }
            }
            if (exeUrl is null || sumsUrl is null)
                throw new UpdateException($"La release {version} non contiene ancora l'eseguibile e il suo SHA-256");

            var sha = ParseSums(await _http.GetStringAsync(sumsUrl, cts.Token))
                      ?? throw new UpdateException($"SHA-256 di {ExeAsset} assente nella release {version}");
            // GitHub calcola per conto suo l'impronta di ogni file: se c'e', deve concordare
            if (digest is not null && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(digest[7..], sha, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException($"SHA-256 della release {version} non coerente: aggiornamento rifiutato");

            var notes = r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            var page = r.TryGetProperty("html_url", out var h) ? h.GetString() ?? ReleasesPage : ReleasesPage;
            return new UpdateInfo(version, notes, page, exeUrl, size, sha);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new UpdateException("GitHub non risponde"); }
        catch (HttpRequestException ex) { throw new UpdateException("GitHub non raggiungibile: " + ex.Message, ex); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new UpdateException("Risposta di GitHub non riconosciuta (un proxy la sta sostituendo?)", ex);
        }
    }

    public async Task<string> DownloadAsync(UpdateInfo info, string dir, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, $"DuckPrinterManager-{info.Version}.exe");
        if (File.Exists(target) && await HashAsync(target, ct) == info.Sha256) return target;

        var part = target + ".part";
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            stall.CancelAfter(StallTimeout);
            using var res = await _http.GetAsync(info.ExeUrl, HttpCompletionOption.ResponseHeadersRead, stall.Token);
            res.EnsureSuccessStatusCode();
            var total = res.Content.Headers.ContentLength ?? info.Size;
            string hash;
            await using (var src = await res.Content.ReadAsStreamAsync(stall.Token))
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buf = new byte[1 << 17];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, stall.Token)) > 0)
                {
                    stall.CancelAfter(StallTimeout); // il limite vale per i dati fermi, non per una linea lenta
                    sha.AppendData(buf, 0, n);
                    await dst.WriteAsync(buf.AsMemory(0, n), stall.Token);
                    done += n;
                    if (total > 0) progress?.Report(Math.Min(1.0, (double)done / total));
                }
                hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            }
            if (hash != info.Sha256) throw new UpdateException("Il file scaricato non corrisponde all'SHA-256 pubblicato: scartato");
            File.Move(part, target, overwrite: true);
            return target;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new UpdateException("Download interrotto: nessun dato per 60 secondi"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException) { throw new UpdateException("Download non riuscito: " + ex.Message, ex); }
        finally { TryDelete(part); }
    }

    /// <summary>Mette la versione nuova accanto a quella in uso, sullo stesso disco: Commit sara' un cambio di nome.</summary>
    public static void Stage(string downloaded, string exe)
    {
        try { File.Copy(downloaded, exe + ".new", overwrite: true); }
        catch (UnauthorizedAccessException ex)
        {
            throw new UpdateException($"Non si puo' scrivere in {Path.GetDirectoryName(exe)}: sposta l'eseguibile in una cartella tua (es. Documenti) oppure sostituiscilo a mano", ex);
        }
        catch (IOException ex) { throw new UpdateException("Copia della nuova versione non riuscita: " + ex.Message, ex); }
        TryDelete(downloaded);
    }

    /// <summary>Scambia l'eseguibile. Dopo il ritorno il percorso di sempre contiene la versione nuova.</summary>
    public static void Commit(string exe, string sha256)
    {
        var fresh = exe + ".new";
        using (var s = File.OpenRead(fresh))
            if (Convert.ToHexString(SHA256.HashData(s)).ToLowerInvariant() != sha256)
                throw new UpdateException("La copia della nuova versione e' danneggiata: aggiornamento annullato");

        var old = exe + ".old";
        TryDelete(old);
        // ancora aperto da un altro PC (eseguibile su una cartella condivisa): si usa un altro nome
        if (File.Exists(old)) old = $"{exe}.old-{Guid.NewGuid():N}";
        try
        {
            File.Move(exe, old);
            try { File.Move(fresh, exe); }
            catch { File.Move(old, exe); throw; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UpdateException("Sostituzione dell'eseguibile non riuscita, resta la versione attuale: " + ex.Message, ex);
        }
    }

    /// <summary>Resti dell'aggiornamento precedente (il vecchio exe resta bloccato finche' il suo processo non e' uscito).</summary>
    public static async Task CleanupAsync(string exe, string tempDir)
    {
        for (int i = 0; i < 5; i++)
        {
            var left = Leftovers(exe, tempDir);
            foreach (var f in left) TryDelete(f);
            if (!left.Any(File.Exists)) return;
            await Task.Delay(2000);
        }
    }

    private static List<string> Leftovers(string exe, string tempDir)
    {
        var list = new List<string>();
        try
        {
            var name = Path.GetFileName(exe);
            list.AddRange(Directory.EnumerateFiles(Path.GetDirectoryName(exe)!, name + ".*")
                .Where(f => Regex.IsMatch(Path.GetFileName(f)[name.Length..], @"^\.(new|old(-[0-9a-f]{32})?)$", RegexOptions.IgnoreCase)));
            if (Directory.Exists(tempDir)) list.AddRange(Directory.EnumerateFiles(tempDir, "DuckPrinterManager-*.exe*"));
        }
        catch { }
        return list;
    }

    public static Version? ParseVersion(string? tag) =>
        tag is not null && Regex.Match(tag.Trim(), @"^v?(\d+\.\d+\.\d+)$") is { Success: true } m && Version.TryParse(m.Groups[1].Value, out var v) ? v : null;

    /// <summary>2.1.0.0 (assembly) e 2.1.0 (tag) sono la stessa versione.</summary>
    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    private static string? ParseSums(string text) =>
        Regex.Match(text, @"^([0-9a-fA-F]{64})\s+\*?" + Regex.Escape(ExeAsset) + @"\s*$", RegexOptions.Multiline) is { Success: true } m
            ? m.Groups[1].Value.ToLowerInvariant() : null;

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var s = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose() => _http.Dispose();
}
