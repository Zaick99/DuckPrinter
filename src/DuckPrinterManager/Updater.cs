using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using DuckPrinterManager.Core.Services;
using DuckPrinterManager.Dialogs;
using DuckPrinterManager.Ui;

namespace DuckPrinterManager;

public enum UpdatePhase { Idle, Checking, Available, Downloading, Ready }

/// <summary>
/// Aggiornamenti visti dall'app: controllo all'avvio e ogni 12 ore, download, installazione subito
/// (con riavvio) o alla chiusura. Vive sul thread dell'interfaccia.
/// </summary>
public static class Updater
{
    private static readonly UpdateService Service = new();
    private static readonly DispatcherTimer Timer = new() { Interval = TimeSpan.FromSeconds(8) };
    private static bool _restart;
    private static Version? _announced;

    public static UpdatePhase Phase { get; private set; }
    public static UpdateInfo? Info { get; private set; }
    public static double Progress { get; private set; }
    public static string LastResult { get; private set; } = "";
    public static event Action? Changed;

    public static Version Current { get; } = typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);

    private static string Exe => Environment.ProcessPath ?? "";

    /// <summary>Solo l'eseguibile unico si sostituisce da solo; una build in cartella (dll accanto) no.</summary>
    private static bool CanSelfUpdate => Exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
        && !File.Exists(Path.Combine(AppContext.BaseDirectory, "DuckPrinterManager.dll"));

    public static void Start()
    {
        if (CanSelfUpdate) _ = UpdateService.CleanupAsync(Exe, AppPaths.TempDir);
        AnnounceNewVersion();
        Timer.Tick += async (_, _) =>
        {
            Timer.Interval = TimeSpan.FromHours(12);
            if (AppHost.Config.UpdateCheck) await CheckAsync(manual: false);
        };
        Timer.Start();
    }

    private static void AnnounceNewVersion()
    {
        var cfg = AppHost.Config;
        var now = Current.ToString(3);
        if (cfg.LastVersion == now) return;
        var updated = cfg.LastVersion.Length > 0;
        cfg.LastVersion = now;
        try { cfg.Save(AppPaths.Config); } catch (Exception ex) { AppHost.TryLog("WARN", "Configurazione non salvata: " + ex.Message); }
        if (!updated) return;
        AppHost.TryLog("INFO", $"Duck Printer aggiornato alla {now}");
        Toast.Success($"Aggiornato alla {now}", "La nuova versione e' attiva. La coda e le impostazioni sono rimaste com'erano.",
            "Novita'", () => OpenPage($"{UpdateService.ReleasesPage}/tag/v{now}"));
    }

    public static async Task CheckAsync(bool manual)
    {
        if (Phase is not (UpdatePhase.Idle or UpdatePhase.Available)) return;
        Set(UpdatePhase.Checking);
        try
        {
            Info = await Service.CheckAsync(Current);
            LastResult = Info is null ? $"Hai l'ultima versione (controllato alle {DateTime.Now:HH:mm})" : $"Disponibile la {Info.Version}";
            Set(Info is null ? UpdatePhase.Idle : UpdatePhase.Available);
        }
        catch (Exception ex)
        {
            LastResult = ex.Message;
            Set(Info is null ? UpdatePhase.Idle : UpdatePhase.Available);
            AppHost.TryLog("WARN", "Controllo aggiornamenti: " + ex.Message);
            return;
        }
        if (Info is null) return;
        if (_announced != Info.Version) AppHost.TryLog("INFO", $"Disponibile Duck Printer {Info.Version} (in uso {Current.ToString(3)})");
        if (AppHost.Config.UpdateOnExit && CanSelfUpdate)
        {
            if (await PrepareAsync())
                Toast.Info($"Duck Printer {Info.Version} pronto", "Verra' installato quando chiudi l'app.", "Riavvia ora", AskAndRestart);
        }
        else if (!manual && _announced != Info.Version)
            Toast.Info($"Disponibile Duck Printer {Info.Version}", $"Stai usando la {Current.ToString(3)}.", "Aggiorna", () => _ = InstallAsync());
        _announced = Info.Version;
    }

    /// <summary>Clic su "Aggiorna": novita', conferma, download, riavvio.</summary>
    public static async Task InstallAsync()
    {
        if (Info is null || Phase is not (UpdatePhase.Available or UpdatePhase.Ready)) return;
        if (!CanSelfUpdate) { OpenPage(Info.PageUrl); return; }
        if (Phase == UpdatePhase.Ready) { AskAndRestart(); return; }
        if (!DuckDialog.Confirm(Application.Current.MainWindow, $"Aggiornare alla {Info.Version}?", Consequences(), "Aggiorna")) return;
        if (await PrepareAsync()) Restart();
    }

    private static void AskAndRestart()
    {
        if (Phase == UpdatePhase.Ready && DuckDialog.Confirm(Application.Current.MainWindow, $"Riavviare e passare alla {Info!.Version}?", Consequences(), "Riavvia"))
            Restart();
    }

    private static string Consequences()
    {
        var running = AppHost.Scheduler.RunningCount;
        return "L'app si chiude e si riapre da sola. La coda dei task e le impostazioni restano."
            + (running > 0 ? $"\n\n{running} task in esecuzione vengono interrotti e ripartono dopo il riavvio." : "")
            + (AppHost.Ad.IsLoggedIn ? "\n\nDovrai rifare l'accesso ad Active Directory: la password non viene mai salvata su disco." : "");
    }

    private static async Task<bool> PrepareAsync()
    {
        var info = Info!;
        Progress = 0;
        Set(UpdatePhase.Downloading);
        try
        {
            var progress = new Progress<double>(p => { if (p - Progress >= 0.01 || p >= 1) { Progress = p; Changed?.Invoke(); } });
            var file = await Service.DownloadAsync(info, AppPaths.TempDir, progress);
            await Task.Run(() => UpdateService.Stage(file, Exe));
            LastResult = $"La {info.Version} e' pronta: si installa alla chiusura";
            Set(UpdatePhase.Ready);
            return true;
        }
        catch (Exception ex)
        {
            LastResult = ex.Message;
            Set(UpdatePhase.Available);
            AppHost.TryLog("ERR", "Aggiornamento: " + ex.Message);
            Toast.Warning("Aggiornamento non riuscito", ex.Message, "Apri la pagina", () => OpenPage(info.PageUrl));
            return false;
        }
    }

    private static void Restart()
    {
        _restart = true;
        Application.Current.Shutdown();
    }

    /// <summary>Ultimo passo alla chiusura, con scheduler fermo, coda salvata e istanza unica rilasciata.</summary>
    public static void OnExit()
    {
        if (Phase != UpdatePhase.Ready || Info is null) return;
        try { UpdateService.Commit(Exe, Info.Sha256); }
        catch (Exception ex)
        {
            AppHost.TryLog("ERR", "Aggiornamento: " + ex.Message);
            if (_restart) MessageBox.Show(ex.Message, "Duck Printer Manager", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        if (!_restart) return;
        try { Process.Start(new ProcessStartInfo(Exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(Exe)! }); }
        catch (Exception ex) { AppHost.TryLog("ERR", "Riavvio dopo l'aggiornamento: " + ex.Message); }
    }

    public static void OpenPage(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { AppHost.TryLog("WARN", "Browser non avviato: " + ex.Message); }
    }

    private static void Set(UpdatePhase p) { Phase = p; Changed?.Invoke(); }
}
