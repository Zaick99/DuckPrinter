using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using DuckPrinterManager.Core.Native;

namespace DuckPrinterManager.Core.Services;

/// <summary>Percorsi di stampanti condivise (\\PC\condivisione): sui PC diventano una porta locale.</summary>
public static partial class SharePath
{
    // vietati da Windows nei nomi di condivisione; la virgola separa gli indirizzi nei campi dell'app
    [GeneratedRegex(@"^[^\\/:*?""<>|+=;,\[\]\p{C}]{1,80}$")]
    private static partial Regex ShareChars();

    [GeneratedRegex(@"[^\p{L}\p{Nd}_.-]+")]
    private static partial Regex NotSimple();

    public static bool IsShare(string? s) => s is not null && s.TrimStart().StartsWith(@"\\", StringComparison.Ordinal);

    public static bool IsValidShareName(string s) => ShareChars().IsMatch(s) && s.Trim() == s && !s.EndsWith('$');

    public static string Build(string host, string share) => $@"\\{host}\{share}";

    /// <summary>\\PC\condivisione -> le due parti, null se non e' un percorso valido.</summary>
    public static (string Host, string Share)? Parse(string? s)
    {
        if (!IsShare(s)) return null;
        var parts = s!.Trim()[2..].Split('\\');
        if (parts.Length != 2 || !ShareChars().IsMatch(parts[1])) return null;
        var h = DuckCore.ParseHosts(parts[0]);
        return h.Valid.Count == 1 && h.Invalid.Count == 0 ? (h.Valid[0], parts[1].Trim()) : null;
    }

    // come si legge nel nome della stampante o del driver -> nome della condivisione
    private static readonly (string Find, string Name)[] Brands =
    [
        ("Hewlett-Packard", "HP"), ("Hewlett Packard", "HP"), ("Konica", "Konica"), ("Minolta", "Konica"), ("Triumph-Adler", "TriumphAdler"),
        .. new[] { "HP", "Canon", "Epson", "Brother", "Kyocera", "Ricoh", "Xerox", "Lexmark", "Samsung", "Zebra", "OKI", "Sharp", "Toshiba",
            "Olivetti", "Dell", "Develop", "Dymo", "Citizen", "Bixolon", "Fujitsu", "Panasonic", "Pantum", "Sato", "TSC", "Evolis", "Honeywell",
            "Intermec", "Datamax", "Brady", "Lanier", "Nashuatec", "Gestetner", "Utax", "Fargo", "Godex", "Custom" }.Select(b => (b, b)),
    ];

    /// <summary>
    /// Nome semplice proposto per la condivisione: la marca ("HP"). Se il driver non la dice si cerca nel nome
    /// della stampante, poi vale la sua prima parola. Se sul PC e' gia' usato si aggiunge un numero: "HP2".
    /// </summary>
    public static string Suggest(string printerName, string driver, IEnumerable<string> used)
    {
        static string? Brand(string s) => Brands.Where(b => Regex.IsMatch(s, @"(?<![\p{L}\p{Nd}])" + Regex.Escape(b.Find) + @"(?!\p{L})", RegexOptions.IgnoreCase)).Select(b => b.Name).FirstOrDefault();
        var name = Brand(driver) ?? Brand(printerName)
            ?? NotSimple().Split(printerName).Select(w => w.Trim('-', '.', '_')).FirstOrDefault(w => w.Length > 0) ?? "Stampante";
        if (name.Length > 30) name = name[..30];
        var taken = new HashSet<string>(used, StringComparer.OrdinalIgnoreCase);
        var free = name;
        for (int i = 2; taken.Contains(free); i++) free = name + i;
        return free;
    }

    /// <summary>UN indirizzo di stampante: IP, nome host o percorso condiviso. null se non valido.</summary>
    public static string? ParseAddress(string text)
    {
        if (IsShare(text)) return Parse(text) is { } p ? Build(p.Host, p.Share) : null;
        var a = DuckCore.ParseHosts(text);
        return a.Valid.Count == 1 && a.Invalid.Count == 0 ? a.Valid[0] : null;
    }

    /// <summary>Elenco misto di indirizzi e percorsi condivisi (questi separati da virgola, punto e virgola o a capo).</summary>
    public static (List<string> Valid, List<string> Invalid) ParseList(string text)
    {
        List<string> valid = [], invalid = [];
        foreach (var piece in text.Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // "\\pc" da solo resta un nome di PC, come prima
            if (IsShare(piece) && piece[2..].Contains('\\'))
            {
                if (Parse(piece) is { } p) valid.Add(Build(p.Host, p.Share)); else invalid.Add(piece);
                continue;
            }
            var h = DuckCore.ParseHosts(piece);
            valid.AddRange(h.Valid);
            invalid.AddRange(h.Invalid);
        }
        return (valid.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), invalid);
    }

    /// <summary>Nome da usare nel percorso: quello scritto, o quello vero del PC se e' stato indicato un IP.</summary>
    public static string HostFor(string asked, string computerName) =>
        computerName.Length > 0 && (IPAddress.TryParse(asked, out _) || asked.Equals("localhost", StringComparison.OrdinalIgnoreCase)) ? computerName : asked;

    /// <summary>Stesso PC, scritto con o senza dominio.</summary>
    public static bool SameHost(string a, string b) =>
        IPAddress.TryParse(a, out _) || IPAddress.TryParse(b, out _)
            ? a.Equals(b, StringComparison.OrdinalIgnoreCase)
            : a.Split('.')[0].Equals(b.Split('.')[0], StringComparison.OrdinalIgnoreCase);
}

public sealed class RemotePrinter
{
    public string Name { get; set; } = "";
    public string Driver { get; set; } = "";
    public string Port { get; set; } = "";
    public bool Shared { get; set; }
    public string ShareName { get; set; } = "";

    /// <summary>Fuori le stampanti virtuali, quelle redirette da Desktop remoto e quelle gia' collegate a un'altra condivisione.</summary>
    public bool CanShare =>
        !SharePath.IsShare(Name) && !SharePath.IsShare(Port)
        && !Regex.IsMatch(Port, @"^(PORTPROMPT:|nul:?$|SHRFAX:|FILE:|XPSPort:|TS\d+)", RegexOptions.IgnoreCase)
        && !Regex.IsMatch(Driver, @"Print to PDF|XPS Document Writer|OneNote|Shared Fax|Remote Desktop Easy Print", RegexOptions.IgnoreCase);
}

/// <param name="UsedNames">Tutte le condivisioni del PC, cartelle comprese: un nome nuovo non puo' ripeterle.</param>
public sealed record RemotePrinters(string Computer, List<RemotePrinter> Printers, List<string> UsedNames);

/// <param name="Reachable">false: condivisa, ma da questo PC la porta 445 non risponde (firewall).</param>
public sealed record ShareOutcome(string ShareName, bool Already, bool Reachable);

public sealed class ShareException(string message) : Exception(message);

/// <summary>Legge le stampanti di un PC e ne attiva la condivisione, con gli stessi account dei task.</summary>
public sealed class PrinterShares(PowerShellRunner ps, Func<AppConfig> config, CredentialGuard credentials, HostAccounts accounts)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private sealed class Reply
    {
        public string Error { get; set; } = "";
        public bool Denied { get; set; }
        public bool BadPassword { get; set; }
        public string Account { get; set; } = "";
        public string Name { get; set; } = "";
        public List<RemotePrinter> Printers { get; set; } = [];
        public List<string> Used { get; set; } = [];
        public string ShareName { get; set; } = "";
        public bool Already { get; set; }
    }

    public async Task<RemotePrinters> ListAsync(string host, Action<string, string> log, CancellationToken ct = default)
    {
        var r = await RunAsync(host, "list", "", "", "", log, ct);
        if (HostDiagnostics.WrongHost(host, r.Name))
            throw new ShareException($"Il nome {host} porta al PC {r.Name}: il DNS non e' aggiornato (o e' un alias).");
        return new(r.Name, r.Printers.Where(p => p.CanShare).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToList(),
            [.. r.Used, .. r.Printers.Where(p => p.Shared).Select(p => p.ShareName)]);
    }

    public async Task<ShareOutcome> ShareAsync(string host, string computer, string printer, string shareName, Action<string, string> log, CancellationToken ct = default)
    {
        var r = await RunAsync(host, "share", computer, printer, shareName, log, ct);
        return new(r.ShareName, r.Already, await Network.PortOpenAsync(host, 445, 3000, ct));
    }

    private async Task<Reply> RunAsync(string host, string action, string expected, string printer, string shareName, Action<string, string> log, CancellationToken ct)
    {
        var cfg = config();
        if (!await Network.IsOnlineAsync(host, cfg.PingTimeoutMs, cfg.PingTcpFallback, ct))
            throw new ShareException($"{host} non risponde: per leggere e condividere le sue stampanti deve essere acceso e in rete.");
        var ad = await credentials.GetAsync(ct);
        if (ad is not null) ad = ad with { User = TaskExecutor.QualifyUser(ad.User, cfg.Domain) };
        var input = new { Host = host, Creds = accounts.Order(host, ad, cfg.DeployUseAdCredentials), Action = action, Expected = expected, Printer = printer, ShareName = shareName };
        var res = await ps.RunAsync("HostShare.ps1", input, log, TimeSpan.FromMinutes(5), ct);
        if (!res.HasResult) throw new ShareException(res.ErrorText);
        var r = res.Result.Deserialize<Reply>(Json)!;
        if (r.BadPassword) await credentials.ReportBadPasswordAsync(ct);
        if (r.Account.Length > 0) accounts.Set(host, r.Account);
        if (r.Error.Length == 0) return r;
        if (!r.Denied) throw new ShareException(r.Error);
        accounts.Forget(host);
        throw new ShareException($"Accesso negato su {host}: l'account deve essere amministratore locale del PC."
            + (ad is null ? " Accedi con un account amministrativo e riprova." : "") + $"\n\n{r.Error}");
    }
}
