using System.Text;
using DuckPrinterManager.Core.Models;

namespace DuckPrinterManager.Core.Services;

/// <summary>Elenco dei task in CSV per Excel in italiano: separatore ";" e BOM UTF-8.</summary>
public static class TaskReport
{
    public static string ToCsv(IEnumerable<TaskInfo> tasks)
    {
        var sb = new StringBuilder("\uFEFF");
        Row(sb, "PC", "Operazione", "Dettaglio", "Stato", "Tentativi", "Errori", "Trovato spento", "Creato", "Ultimo tentativo", "Completato", "Esito", "Task");
        foreach (var t in tasks)
            Row(sb, t.Host, t.Action == TaskActions.Deploy ? "Installazione" : "Rimozione", t.Label, Models.TaskStatus.Display(t.Status),
                t.Attempts.ToString(), t.Errors.ToString(), t.OfflineHits.ToString(), When(t.Created), When(t.LastCheck), When(t.CompletedAt),
                t.Status == Models.TaskStatus.Done || t.LastError.Length == 0 ? t.LastMessage : t.LastError, t.Id);
        return sb.ToString();
    }

    private static void Row(StringBuilder sb, params string[] cells) => sb.AppendJoin(';', cells.Select(Cell)).Append("\r\n");

    private static string Cell(string v)
    {
        v = v.ReplaceLineEndings(" ");
        // i messaggi arrivano dai PC: un testo che inizia cosi' verrebbe eseguito da Excel come formula
        if (v.Length > 0 && "=+-@\t".Contains(v[0])) v = "'" + v;
        return v.AsSpan().IndexOfAny(";\"") >= 0 ? $"\"{v.Replace("\"", "\"\"")}\"" : v;
    }

    private static string When(long ts) => ts <= 0 ? "" : DateTimeOffset.FromUnixTimeSeconds(ts).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
}
