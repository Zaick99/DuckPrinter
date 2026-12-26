using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DuckPrinterManager.Core.Services;

public enum CheckState { Ok, Warning, Failed }

public sealed record CheckStep(CheckState State, string Title, string Detail);

public sealed record InstalledPrinter(string Name, string Driver, string Port, string Address);

public sealed class HostReport
{
    public List<CheckStep> Steps { get; } = [];
    public List<InstalledPrinter> Printers { get; } = [];
    public CheckState Verdict { get; set; } = CheckState.Failed;
    public string Summary { get; set; } = "";
}

/// <summary>
/// "Perche' su questo PC non va?": controlla nome, rete, porte, account e spooler con gli stessi
/// accessi di un task, senza modificare nulla, e traduce il risultato in una cosa da fare.
/// </summary>
public sealed class HostDiagnostics(PowerShellRunner ps, Func<AppConfig> config, CredentialGuard credentials, HostAccounts accounts)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private sealed class Account
    {
        public string Who { get; set; } = "";
        public string? Smb { get; set; }
        public string? Winrm { get; set; }
        public string? Wmi { get; set; }
        public bool BadPassword { get; set; }
        /// <summary>Come nei task: basta WinRM, oppure WMI insieme alla share per scambiare i file.</summary>
        public bool Works => Winrm == "" || Wmi == "" && Smb == "";
    }

    private sealed class Info
    {
        public string Name { get; set; } = "";
        public string Os { get; set; } = "";
        public string User { get; set; } = "";
        public bool Admin { get; set; }
        public string Spooler { get; set; } = "";
        public double FreeGb { get; set; }
        public bool Reboot { get; set; }
        public List<InstalledPrinter> Printers { get; set; } = [];
    }

    private sealed class Result
    {
        public string? Error { get; set; }
        public List<Account> Accounts { get; set; } = [];
        public Info? Info { get; set; }
    }

    public async Task<HostReport> RunAsync(string host, Action<string, string> log, Action<CheckStep>? onStep = null, CancellationToken ct = default)
    {
        var cfg = config();
        var rep = new HostReport();
        void Add(CheckState s, string t, string d)
        {
            rep.Steps.Add(new CheckStep(s, t, d));
            onStep?.Invoke(rep.Steps[^1]);
        }

        // ---- nome e rete
        try
        {
            var ips = (await Dns.GetHostAddressesAsync(host, ct)).Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()).ToList();
            Add(CheckState.Ok, "Nome", string.Join(", ", ips));
        }
        catch (SocketException)
        {
            Add(CheckState.Failed, "Nome", "Il DNS non conosce questo nome");
            rep.Summary = "Il nome non esiste nel DNS: controlla che sia scritto bene o che il PC sia ancora in uso.";
            return rep;
        }

        var ping = await PingAsync(host, cfg.PingTimeoutMs);
        int[] ports = [445, 5985, 135];
        var open = await Task.WhenAll(ports.Select(p => PortAsync(host, p, ct)));
        Add(ping ? CheckState.Ok : open.Any(o => o) ? CheckState.Warning : CheckState.Failed, "Ping", ping ? "Risponde" : "Nessuna risposta");
        Add(open[0] ? CheckState.Ok : CheckState.Warning, "Condivisione file (445)", open[0] ? "Aperta" : "Chiusa");
        Add(open[1] ? CheckState.Ok : CheckState.Warning, "WinRM (5985)", open[1] ? "Aperta" : "Chiusa");
        Add(open[2] ? CheckState.Ok : CheckState.Warning, "WMI (135)", open[2] ? "Aperta" : "Chiusa");
        if (!ping && !open.Any(o => o))
        {
            rep.Summary = "Il PC e' spento o non raggiungibile. I task in coda partono da soli appena torna in rete.";
            return rep;
        }
        if (!open[1] && !(open[0] && open[2]))
        {
            rep.Summary = "Il PC e' acceso ma il firewall blocca la gestione remota: serve WinRM (5985), oppure condivisione file (445) e WMI (135) insieme.";
            return rep;
        }

        // ---- account
        var ad = await credentials.GetAsync(ct);
        if (ad is not null) ad = ad with { User = TaskExecutor.QualifyUser(ad.User, cfg.Domain) };
        var creds = accounts.Order(host, ad, cfg.DeployUseAdCredentials); // lo stesso ordine di un task
        var res = await ps.RunAsync("HostCheck.ps1", new { Host = host, Creds = creds }, log, TimeSpan.FromMinutes(4), ct);
        if (!res.HasResult) { rep.Summary = res.ErrorText; return rep; }
        var r = res.Result.Deserialize<Result>(Json)!;
        if (r.Accounts.Any(a => a.BadPassword)) await credentials.ReportBadPasswordAsync(ct);
        if (!string.IsNullOrEmpty(r.Error)) { rep.Summary = r.Error; return rep; }

        foreach (var a in r.Accounts)
        {
            var why = a.BadPassword ? "Password rifiutata"
                : string.Join(" · ", new[] { ("WinRM", a.Winrm), ("condivisione", a.Smb), ("WMI", a.Wmi) }
                    .Where(x => x.Item2 is not null).Select(x => $"{x.Item1}: {(x.Item2 == "" ? "ok" : Short(x.Item2!))}"));
            Add(a.Works ? CheckState.Ok : CheckState.Warning, "Account " + a.Who, why);
        }

        if (r.Accounts.FirstOrDefault(a => a.Works) is not { } good)
        {
            rep.Summary = r.Accounts.Any(a => a.BadPassword)
                ? "La password e' stata rifiutata. Se altrove funziona, il PC probabilmente non e' piu' collegato al dominio."
                : "Nessun account riesce a gestire il PC: deve essere amministratore locale (gruppo Administrators, anche tramite un gruppo di dominio)."
                  + (ad is null ? " Accedi ad Active Directory con un account amministrativo e ripeti il controllo." : "");
            return rep;
        }

        // ---- stato del PC
        if (r.Info is { } i)
        {
            rep.Printers.AddRange(i.Printers);
            if (WrongHost(host, i.Name))
            {
                Add(CheckState.Failed, "Identita'", $"Risponde il PC {i.Name}");
                rep.Summary = $"Il nome {host} porta al PC {i.Name}: il DNS non e' aggiornato. I task si fermano senza toccare nulla finche' il record non e' corretto.";
                return rep;
            }
            Add(CheckState.Ok, "Sistema", i.Os.Trim() + (i.User.Length > 0 ? $" · collegato {i.User}" : " · nessun utente collegato"));
            if (!i.Admin) Add(CheckState.Failed, "Diritti", "L'account entra ma non e' amministratore");
            Add(i.Spooler == "Running" ? CheckState.Ok : CheckState.Warning, "Spooler di stampa", i.Spooler == "Running" ? "Attivo" : $"Non attivo ({i.Spooler}): il task prova ad avviarlo");
            Add(i.FreeGb >= 2 ? CheckState.Ok : CheckState.Warning, "Spazio su disco", $"{i.FreeGb:0.#} GB liberi");
            if (i.Reboot) Add(CheckState.Warning, "Riavvio", "Windows aspetta un riavvio: puo' bloccare l'installazione dei driver");
        }
        rep.Verdict = r.Info is { Admin: false } ? CheckState.Failed
            : r.Info is null || r.Info.Spooler != "Running" || r.Info.FreeGb < 2 || r.Info.Reboot ? CheckState.Warning : CheckState.Ok;
        rep.Summary = rep.Verdict switch
        {
            CheckState.Failed => $"{good.Who} entra nel PC ma non e' amministratore locale: l'installazione verrebbe rifiutata.",
            CheckState.Warning => $"Il PC e' gestibile con {good.Who}, ma controlla i punti segnalati.",
            _ => $"Pronto: i task useranno {good.Who}{(good.Winrm == "" ? " tramite WinRM" : " tramite WMI")}.",
        };
        return rep;
    }

    /// <summary>Stessa regola dei payload (RemoteCommon.ps1): si confronta il nome breve, di 15 caratteri al massimo.</summary>
    public static bool WrongHost(string asked, string actual)
    {
        if (actual.Length == 0 || IPAddress.TryParse(asked, out _) || asked.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return false;
        var want = asked.Split('.')[0];
        if (want.Length > 15 && actual.Length == 15) want = want[..15];
        return !want.Equals(actual, StringComparison.OrdinalIgnoreCase);
    }

    private static string Short(string m)
    {
        m = Regex.Replace(m, @"\s+", " ").Trim();
        return m.Length > 160 ? m[..157] + "..." : m;
    }

    private static async Task<bool> PingAsync(string host, int timeoutMs)
    {
        try { using var p = new Ping(); return (await p.SendPingAsync(host, timeoutMs)).Status == IPStatus.Success; }
        catch { return false; }
    }

    private static async Task<bool> PortAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(3000);
            await c.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (SocketException) { return false; }
    }
}
