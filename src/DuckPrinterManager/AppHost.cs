using System.IO;
using System.Windows.Threading;
using DuckPrinterManager.Core.Native;
using DuckPrinterManager.Core.Services;

namespace DuckPrinterManager;

/// <summary>Servizi applicativi condivisi fra le pagine (un'istanza per processo).</summary>
public static class AppHost
{
    public static AppConfig Config { get; private set; } = new();
    public static DuckCore Core { get; private set; } = null!;
    public static PowerShellRunner Ps { get; private set; } = null!;
    public static AdService Ad { get; private set; } = null!;
    public static Scheduler Scheduler { get; private set; } = null!;
    public static Reparti Reparti { get; } = new();
    public static HostDiagnostics Diagnostics { get; private set; } = null!;
    public static PrinterShares Shares { get; private set; } = null!;
    private static HostAccounts _hostAccounts = null!;

    /// <summary>Il dominio ha rifiutato la password della sessione (utente): i task non la usano piu'.</summary>
    public static event Action<string>? CredentialsRejected;

    public static event Action? ConfigChanged;
    public static event Action? RepartiChanged;

    /// <summary>Impostazioni o coda illeggibili all'avvio: cosa e' successo e dove sono le copie.</summary>
    public static string? StartupProblem { get; private set; }

    /// <summary>Le parti che possono mancare in un eseguibile guasto: core nativo e script incorporati.</summary>
    public static bool SelfTest()
    {
        try
        {
            using var core = new DuckCore();
            return DuckCore.NormalizeMac("00:11:22:aa:bb:cc") == "001122aabbcc" && PowerShellRunner.GetScriptText("RemoteDeploy.ps1").Contains("Assert-DuckHost");
        }
        catch { return false; }
    }

    public static void Start()
    {
        AppPaths.Ensure();
        Config = AppConfig.Load(AppPaths.Config, AppPaths.LegacyConfig);
        Core = new DuckCore();
        Ps = new PowerShellRunner(AppPaths.ScriptsDir, () => Config.PowerShellPath);
        Ad = new AdService(Ps, Core, () => Config) { SelectedDc = string.IsNullOrWhiteSpace(Config.DomainController) ? "Automatico" : Config.DomainController };

        try
        {
            var n = Core.Load(AppPaths.Tasks);
            Core.Log("INFO", $"Avvio: {n} task ripristinati dalla coda");
        }
        catch (Exception ex)
        {
            // il prossimo salvataggio riscrive questi file: prima se ne tiene una copia
            var kept = AppConfig.KeepBad(AppPaths.Tasks) | AppConfig.KeepBad(AppPaths.Tasks + ".bak");
            StartupProblem = $"La coda dei task non si legge ({ex.Message}) e riparte vuota.{(kept ? "\nIl file originale e' in duck_tasks.json.bad." : "")}";
            Core.Log("ERR", "Coda task non leggibile, si riparte vuoti: " + ex.Message);
        }
        if (Config.LoadError is { } bad)
        {
            Core.Log("ERR", "Impostazioni non leggibili, in uso quelle predefinite: " + bad);
            StartupProblem = $"Le impostazioni non si leggono e sono in uso quelle predefinite: {bad}\n\nLo scheduler parte in pausa: controlla le Impostazioni prima di riprenderlo."
                + (StartupProblem is null ? "" : "\n\n" + StartupProblem);
        }
        Core.Log("INFO", $"PowerShell: {Ps.Executable}");

        var guard = new CredentialGuard(() => Ad.Credentials, Ad.VerifyAsync);
        guard.Rejected += user =>
        {
            Core.Log("ERR", $"Il dominio rifiuta la password di {user} (cambiata, scaduta o account bloccato): i task non la usano piu' finche' non rifai l'accesso");
            // arriva dal thread di un task, chi ascolta tocca l'interfaccia
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(Ad.MarkRejected);
            CredentialsRejected?.Invoke(user);
        };
        Ad.LoggedIn += guard.Renewed;
        Ad.PasswordSuspect += async () => { try { await guard.ReportBadPasswordAsync(); } catch (Exception ex) { TryLog("WARN", "Verifica della password: " + ex.Message); } };
        _hostAccounts = new HostAccounts(AppPaths.HostAccounts);
        Diagnostics = new HostDiagnostics(Ps, () => Config, guard, _hostAccounts);
        Shares = new PrinterShares(Ps, () => Config, guard, _hostAccounts);
        var exec = new TaskExecutor(Ps, () => Config, guard, _hostAccounts);
        Scheduler = new Scheduler(Core, exec, () => Config);
        Scheduler.Start(paused: !Config.SchedulerAutoStart || Config.LoadError is not null);

        // Appena si accede con un account AD, i task fermi per "accesso negato" ripartono subito
        // (senza aspettare i 5 minuti del prossimo tentativo): ora hanno un account in piu' da provare.
        Ad.SessionChanged += () =>
        {
            if (!Ad.IsLoggedIn || Ad.NeedsRenewal) return;
            try
            {
                var ids = Core.ListTasks()
                    .Where(t => t.Status == DuckPrinterManager.Core.Models.TaskStatus.Retry && t.LastMessage.Contains("Accesso negato", StringComparison.OrdinalIgnoreCase))
                    .Select(t => t.Id).ToList();
                if (ids.Count > 0) Core.Log("INFO", $"Accesso AD: {Core.CheckNow(ids)} task in 'accesso negato' riprovati subito");
            }
            catch (Exception ex) { TryLog("WARN", "Ripresa dei task dopo l'accesso: " + ex.Message); }
        };
    }

    public static void SaveConfig(AppConfig cfg)
    {
        cfg.Clamp();
        cfg.Save(AppPaths.Config);
        var repartiChanged = !string.Equals(cfg.RepartiFile, Config.RepartiFile, StringComparison.OrdinalIgnoreCase);
        if (cfg.DeployUseAdCredentials != Config.DeployUseAdCredentials) _hostAccounts.Clear();
        Config = cfg;
        Theme.ThemeManager.SetTranslucent(cfg.WindowTranslucent);
        Ps.ResetExecutable();
        Scheduler.ApplyConfig();
        Core.Log("INFO", "Impostazioni salvate");
        ConfigChanged?.Invoke();
        if (repartiChanged) _ = LoadRepartiAsync();
    }

    private static DispatcherTimer? _repartiRetry;

    private static DispatcherTimer NewRepartiRetry()
    {
        var t = new DispatcherTimer();
        t.Tick += async (_, _) => { t.Stop(); await LoadRepartiAsync(); };
        return t;
    }

    public static async Task LoadRepartiAsync()
    {
        var before = Reparti.Error;
        await Reparti.LoadAsync(Config.RepartiFile, TimeSpan.FromSeconds(20));
        // share non ancora raggiungibile (avvio con Windows, VPN): si riprova da soli, senza ripetere l'avviso
        _repartiRetry ??= NewRepartiRetry();
        _repartiRetry.Interval = TimeSpan.FromMinutes(before is null ? 1 : 15);
        _repartiRetry.IsEnabled = Reparti.Error is not null;
        if (Reparti.Error is not null && Reparti.Error == before) return;
        if (Reparti.Error is null) Core.Log("INFO", $"Reparti caricati: {Reparti.Items.Count}");
        else Core.Log("WARN", $"Elenco reparti non caricato ({Reparti.Error}): {Config.RepartiFile}");
        RepartiChanged?.Invoke();
    }

    public static void TryLog(string level, string msg)
    {
        // lo scheduler riporta gia' sul file il log del core: qui si scrive solo se il core non c'e'
        try { if (Core is not null) { Core.Log(level, msg); return; } } catch { }
        try { File.AppendAllText(AppPaths.LogFile, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{level,-5}] {msg}{Environment.NewLine}"); } catch { }
    }

    public static void Stop()
    {
        // fuori dal thread dell'interfaccia: qui e' bloccato in attesa, e le continuazioni che lo aspettano
        // non finirebbero mai (8 secondi persi e salvataggio finale della coda saltato)
        try { if (Scheduler is { } s) Task.Run(() => s.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(14)); } catch { }
        try { Core?.Dispose(); } catch { }
    }
}
