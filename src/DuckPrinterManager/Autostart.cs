using Microsoft.Win32;

namespace DuckPrinterManager;

/// <summary>Avvio con Windows, solo per l'utente corrente (HKCU\...\Run): fa fede il registro.</summary>
public static class Autostart
{
    public const string MinimizedArg = "--minimized";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DuckPrinterManager";

    private static string Command => $"\"{Environment.ProcessPath}\" {MinimizedArg}";

    public static bool Enabled
    {
        get
        {
            try { using var k = Registry.CurrentUser.OpenSubKey(RunKey); return k?.GetValue(ValueName) is string; }
            catch { return false; }
        }
    }

    public static void Set(bool on)
    {
        if (!on && !Enabled) return;
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue(ValueName, Command);
        else k.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>L'eseguibile e' stato spostato: la voce segue la posizione attuale.</summary>
    public static void Repair() { if (Enabled) Set(true); }
}
