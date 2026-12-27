using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace DuckPrinterManager.Core.Services;

public static class Network
{
    /// <summary>Ping ICMP; se il firewall lo blocca prova SMB/WinRM/RPC in TCP.</summary>
    public static async Task<bool> IsOnlineAsync(string host, int timeoutMs, bool tcpFallback, CancellationToken ct = default)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(host, timeoutMs);
            if (reply.Status == IPStatus.Success) return true;
        }
        catch (PingException) { }
        catch (SocketException) { }

        if (!tcpFallback) return false;
        foreach (var port in new[] { 445, 5985, 135 })
            if (await PortOpenAsync(host, port, Math.Min(timeoutMs, 2000), ct)) return true;
        return false;
    }

    public static async Task<bool> PortOpenAsync(string host, int port, int timeoutMs, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await client.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
        catch (SocketException) { return false; }
    }

    /// <summary>
    /// IP / hostname / FQDN -> tutte le forme con cui puo' comparire su una porta di stampa
    /// (IP, nome breve, FQDN), cosi' la rimozione trova la coda comunque sia stata creata.
    /// Da un IP non si ricavano MAI altri IP: un record PTR vecchio punta al nome di un'altra stampante
    /// e la rimozione toglierebbe anche quella. Il nome vale solo se riporta esattamente a quell'IP.
    /// </summary>
    public static async Task<List<string>> ExpandIdentityAsync(string target, int timeoutMs = 3000, Func<string, Task<IPHostEntry>>? resolve = null)
    {
        resolve ??= Dns.GetHostEntryAsync;
        // \\PC\condivisione: stessa condivisione, con tutte le forme del nome del PC
        if (SharePath.Parse(target) is { } share)
            return (await ExpandIdentityAsync(share.Host, timeoutMs, resolve)).Select(h => SharePath.Build(h, share.Share)).ToList();
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var t = target.Trim().TrimStart('\\').TrimEnd('.');
        if (t.Length == 0) return [];
        set.Add(t);

        async Task<(string Name, List<string> Ips)?> Lookup(string what)
        {
            try
            {
                var e = await resolve(what).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));
                return (e.HostName?.TrimEnd('.') ?? "", e.AddressList.Where(a => a.AddressFamily == AddressFamily.InterNetwork).Select(a => a.ToString()).Distinct().ToList());
            }
            catch { return null; } // DNS non risolve: si usa quanto scritto
        }

        if (IPAddress.TryParse(t, out _))
        {
            if (await Lookup(t) is { } ptr && ptr.Name.Length > 0 && !IPAddress.TryParse(ptr.Name, out _)
                && await Lookup(ptr.Name) is { } fwd && fwd.Ips.Count == 1 && fwd.Ips[0] == t)
            {
                set.Add(ptr.Name);
                set.Add(ptr.Name.Split('.')[0]);
            }
            return set.ToList();
        }

        set.Add(t.Split('.')[0]);
        if (await Lookup(t) is { } r)
        {
            if (r.Name.Length > 0 && !IPAddress.TryParse(r.Name, out _))
            {
                set.Add(r.Name);
                set.Add(r.Name.Split('.')[0]);
            }
            foreach (var ip in r.Ips) set.Add(ip);
        }
        return set.ToList();
    }
}
