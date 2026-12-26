using System.Collections.Concurrent;
using System.Text.Json;

namespace DuckPrinterManager.Core.Services;

/// <summary>
/// Quale account ha funzionato su ogni PC: al task successivo si parte da quello, senza ripassare
/// da un "accesso negato". Si salva solo il tipo di account, mai nomi o password.
/// </summary>
public sealed class HostAccounts(string path)
{
    public const string Ad = "ad";
    public const string Windows = "windows";

    private readonly object _io = new();
    private readonly ConcurrentDictionary<string, string> _map = Load(path);

    public string? Get(string host) => _map.GetValueOrDefault(host.ToUpperInvariant());

    public void Set(string host, string account)
    {
        var key = host.ToUpperInvariant();
        if (_map.TryGetValue(key, out var old) && old == account) return;
        _map[key] = account;
        Save();
    }

    /// <summary>L'account ricordato non va piu': dal prossimo task si riprovano tutti nell'ordine normale.</summary>
    public void Forget(string host) { if (_map.TryRemove(host.ToUpperInvariant(), out _)) Save(); }

    /// <summary>Account da provare in ordine (null = utente Windows): prima quello che sul PC ha funzionato.</summary>
    public List<PsCredentialInput?> Order(string host, PsCredentialInput? ad, bool adFirst)
    {
        if (ad is null) return [null];
        if (Get(host) is { } known) adFirst = known == Ad;
        return adFirst ? [ad, null] : [null, ad];
    }

    /// <summary>Si riparte dall'ordine scelto nelle impostazioni.</summary>
    public void Clear() { _map.Clear(); Save(); }

    private void Save()
    {
        lock (_io)
        {
            try
            {
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(_map));
                File.Move(path + ".tmp", path, true);
            }
            catch { /* e' solo un'ottimizzazione: al piu' si riprova dall'account predefinito */ }
        }
    }

    private static ConcurrentDictionary<string, string> Load(string path)
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize<ConcurrentDictionary<string, string>>(File.ReadAllText(path)) ?? new(); }
        catch { }
        return new();
    }
}
