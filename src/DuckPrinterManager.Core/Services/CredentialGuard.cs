namespace DuckPrinterManager.Core.Services;

public enum CredentialState { Valid, Rejected, Unknown }

/// <summary>
/// Protegge l'account AD dal blocco. Se la password cambia mentre l'app e' aperta, decine di task
/// in parallelo la userebbero sbagliata su altrettanti PC e l'account verrebbe bloccato in pochi
/// secondi. Prima dell'uso (al massimo ogni 10 minuti) la si verifica UNA volta sul domain
/// controller, con gli altri task in attesa; se e' rifiutata non si usa piu' fino a un nuovo accesso.
/// </summary>
public sealed class CredentialGuard(Func<PsCredentialInput?> session, Func<PsCredentialInput, Task<CredentialState>> verify)
{
    private static readonly TimeSpan Validity = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RecheckAfterFailure = TimeSpan.FromSeconds(30);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private PsCredentialInput? _current;
    private DateTime _checkedAt;
    private bool _rejected;
    private int _renewed;
    private long _loginTicks;

    /// <summary>La password della sessione e' stata rifiutata dal dominio.</summary>
    public event Action<string>? Rejected;

    /// <summary>
    /// Accesso appena riuscito: si riparte da capo anche se la password e' la stessa (account sbloccato,
    /// scadenza prorogata), che dal solo confronto delle credenziali non si vedrebbe.
    /// </summary>
    public void Renewed()
    {
        Interlocked.Exchange(ref _loginTicks, DateTime.UtcNow.Ticks);
        Interlocked.Exchange(ref _renewed, 1);
    }

    /// <summary>Le credenziali della sessione se utilizzabili, altrimenti null.</summary>
    public Task<PsCredentialInput?> GetAsync(CancellationToken ct = default) => CheckAsync(Validity, ct);

    /// <summary>Un PC ha risposto "password errata": puo' essere il PC (fuori dominio) o la password. Decide il DC.</summary>
    public Task<PsCredentialInput?> ReportBadPasswordAsync(CancellationToken ct = default) => CheckAsync(RecheckAfterFailure, ct);

    private async Task<PsCredentialInput?> CheckAsync(TimeSpan maxAge, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        string? rejectedUser = null;
        PsCredentialInput? usable;
        try
        {
            var cred = session();
            if (cred is null) { _current = null; return null; }
            if (Interlocked.Exchange(ref _renewed, 0) == 1) _current = null;
            if (cred != _current)
            {
                // nuovo accesso: vale la verifica fatta dal login, che puo' essere di ore fa
                var login = Interlocked.Read(ref _loginTicks);
                (_current, _checkedAt, _rejected) = (cred, login == 0 ? DateTime.UtcNow : new DateTime(login, DateTimeKind.Utc), false);
            }
            if (!_rejected && DateTime.UtcNow - _checkedAt > maxAge)
            {
                var state = await verify(cred);
                _checkedAt = DateTime.UtcNow;
                // se nel frattempo l'utente ha rifatto l'accesso, il rifiuto riguarda la password vecchia
                if (state == CredentialState.Rejected && Volatile.Read(ref _renewed) == 0) { _rejected = true; rejectedUser = cred.User; }
            }
            usable = _rejected ? null : cred;
        }
        finally { _gate.Release(); }
        if (rejectedUser is not null) Rejected?.Invoke(rejectedUser);
        return usable;
    }
}
