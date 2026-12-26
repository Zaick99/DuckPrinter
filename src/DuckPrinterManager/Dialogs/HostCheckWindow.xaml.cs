using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using DuckPrinterManager.Core.Services;

namespace DuckPrinterManager.Dialogs;

/// <summary>Esito del controllo di un PC (HostDiagnostics): che cosa va, che cosa no, che cosa fare.</summary>
public partial class HostCheckWindow : Window
{
    private readonly string _host;
    private readonly CancellationTokenSource _cts = new();
    private readonly ObservableCollection<object> _rows = [];
    private HostReport? _report;

    public HostCheckWindow(Window owner, string host)
    {
        InitializeComponent();
        Owner = owner;
        _host = host;
        LstSteps.ItemsSource = _rows;
        Title = TitleText.Text = $"Controllo di {host}";
        Loaded += async (_, _) => await RunAsync();
        Closed += (_, _) => _cts.Cancel();
    }

    private async Task RunAsync()
    {
        BtnAgain.IsEnabled = BtnCopy.IsEnabled = false;
        SummaryTitle.Text = "Controllo in corso...";
        SummaryTitle.SetResourceReference(ForegroundProperty, "Label");
        SummaryText.Text = "Nome, rete, account e spooler. Sul PC non viene modificato nulla.";
        PrintersPanel.Visibility = StepsCard.Visibility = Visibility.Collapsed;
        _rows.Clear();
        var steps = new List<CheckStep>();
        HostReport rep;
        try
        {
            // i passi compaiono man mano: l'accesso remoto puo' richiedere anche un minuto
            rep = await AppHost.Diagnostics.RunAsync(_host, (l, m) => AppHost.TryLog(l, $"Controllo {_host}: {m}"),
                s => { steps.Add(s); AddRow(s); }, _cts.Token);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            rep = new HostReport { Summary = "Controllo interrotto: " + ex.Message };
            rep.Steps.AddRange(steps);
        }

        _report = rep;
        (SummaryTitle.Text, var color) = rep.Verdict switch
        {
            CheckState.Ok => ("Tutto a posto", "Green"),
            CheckState.Warning => ("Funziona, con qualche avviso", "Orange"),
            _ => ("C'e' un problema", "Red"),
        };
        SummaryTitle.SetResourceReference(ForegroundProperty, color);
        SummaryText.Text = rep.Summary;
        PrintersPanel.Visibility = rep.Printers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PrintersTitle.Text = $"STAMPANTI INSTALLATE ({rep.Printers.Count})";
        LstPrinters.ItemsSource = rep.Printers.Select(p => new { p.Name, Detail = PrinterDetail(p) }).ToList();
        AppHost.TryLog("INFO", $"Controllo {_host}: {rep.Summary}");
        BtnAgain.IsEnabled = BtnCopy.IsEnabled = true;
    }

    private void AddRow(CheckStep s)
    {
        StepsCard.Visibility = Visibility.Visible;
        _rows.Add(new { s.Title, s.Detail, Fill = (Brush)FindResource(s.State switch { CheckState.Ok => "Green", CheckState.Warning => "Orange", _ => "Red" }) });
    }

    private static string PrinterDetail(InstalledPrinter p) =>
        $"{p.Driver} · {p.Port}" + (string.IsNullOrEmpty(p.Address) || p.Port.Contains(p.Address, StringComparison.OrdinalIgnoreCase) ? "" : $" ({p.Address})");

    private async void OnAgain(object sender, RoutedEventArgs e) => await RunAsync();

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        if (_report is null) return;
        var lines = new List<string> { $"{_host}: {_report.Summary}" };
        lines.AddRange(_report.Steps.Select(s => $"[{s.State switch { CheckState.Ok => "ok", CheckState.Warning => "avviso", _ => "errore" }}] {s.Title}: {s.Detail}"));
        lines.AddRange(_report.Printers.Select(p => $"  {p.Name} · {PrinterDetail(p)}"));
        Clipboard.SetText(string.Join(Environment.NewLine, lines));
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
