using System.Windows;
using System.Windows.Threading;
using DuckPrinterManager.Core.Services;
using DuckPrinterManager.Dialogs;
using DuckPrinterManager.Theme;

namespace DuckPrinterManager;

public partial class App : Application
{
    private Mutex? _single;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // prova di avvio chiesta dalla versione precedente prima di farsi sostituire: niente finestre, niente coda
        if (e.Args.Contains(UpdateService.SelfTestArg))
        {
            Shutdown(AppHost.SelfTest() ? 0 : 1);
            return;
        }

        // Due istanze eseguirebbero due volte la stessa coda di task sugli stessi PC
        _single = new Mutex(true, @"Local\DuckPrinterManager.SingleInstance", out var first);
        if (!first)
        {
            MessageBox.Show("Duck Printer Manager e' gia' aperto.", "Duck Printer Manager", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += OnUiException;
        TaskScheduler.UnobservedTaskException += (_, a) => { AppHost.TryLog("ERR", "Task non osservato: " + a.Exception.GetBaseException().Message); a.SetObserved(); };

        try
        {
            AppHost.Start();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Avvio non riuscito:\n\n" + ex.Message + "\n\nVerificare che duck_core.dll sia accanto all'eseguibile.",
                "Duck Printer Manager", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        ThemeManager.Initialize(this, AppHost.Config.WindowTranslucent);
        Ui.Fx.RegisterPress();
        Ui.Fx.EnableHighFrameRate();
        var w = new MainWindow();
        MainWindow = w;
        if (e.Args.Contains(Autostart.MinimizedArg)) w.WindowState = WindowState.Minimized;
        w.Show();
        try { Autostart.Repair(); } catch (Exception ex) { AppHost.TryLog("WARN", "Avvio con Windows: " + ex.Message); }
        Updater.Start();
        if (AppHost.StartupProblem is { } problem) DuckDialog.Warning(w, "Dati non leggibili", problem);
        await AppHost.LoadRepartiAsync();
    }

    private void OnUiException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppHost.TryLog("ERR", "Errore interfaccia: " + e.Exception);
        var ex = e.Exception.GetBaseException();
        // dove: il primo frame dell'applicazione nello stack (non quelli di WPF)
        var where = (ex.StackTrace ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Contains("DuckPrinterManager")) ?? "";
        DuckDialog.Error(MainWindow, "Errore inatteso", $"{ex.Message}\n\n{ex.GetType().Name}{(where.Length > 0 ? "\n" + where : "")}\n\nDettagli completi nel log.");
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppHost.Stop();
        _single?.Dispose(); // prima del riavvio: la nuova istanza deve trovare il posto libero
        if (AppHost.Scheduler is not null) Updater.OnExit();
        base.OnExit(e);
    }
}
