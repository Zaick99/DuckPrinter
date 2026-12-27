param([string]$CfgJson)
# =====================================================================================
#  Eseguito SUL PC DI DESTINAZIONE. Rimuove tutte le stampanti collegate a una porta che
#  punta a uno degli indirizzi indicati (IP, hostname, FQDN), qualunque sia il nome della
#  porta: "10.1.1.5", "IP_10.1.1.5", "IP_10.1.1.5_1", "pr01.dominio.it", "http://pr01:631/ipp".
#  Confronto per uguaglianza (mai per sottostringa): 10.1.1.5 non tocca 10.1.1.50.
#  Compatibile con Windows PowerShell 5.1. Restituisce sempre una stringa JSON.
# =====================================================================================

$ErrorActionPreference = 'Stop'
$ProgressPreference    = 'SilentlyContinue'
#INCLUDE RemoteCommon.ps1

# Indirizzo cosi' com'e' scritto: senza http://, porta e punto finale. Nient'altro: "pr_12" e' un nome.
function Get-DuckAddress([string]$Value) {
    if (-not $Value) { return '' }
    $x = $Value.Trim().ToLowerInvariant()
    if (Test-DuckShare $x) { return $x }
    if ($x -match '^(?:https?|ipps?|lpr|socket)://\[?([^/\]:]+)') { return $matches[1] }
    return ($x -replace ':\d+$', '').TrimEnd('.')
}

# Indirizzo ricavato dal NOME di una porta. Il suffisso _1, _2 (porte doppie) si toglie solo dopo un IP o
# dopo il prefisso IP_ di Windows: altrove fa parte del nome.
function Get-DuckPortHost([string]$Name) {
    $x = Get-DuckAddress $Name
    if ($x -match '^(?:ip_|tcpip_|tcp_)(.+)$') { return ($matches[1] -replace '_\d+$', '').TrimEnd('.') }
    if ($x -match '^(\d{1,3}(?:\.\d{1,3}){3})_\d+$') { return $matches[1] }
    return $x
}

function Test-DuckPortMatch($Port, [string[]]$Targets) {
    # stampante condivisa: vale il percorso intero, oppure il solo PC che la condivide
    if (Test-DuckShare ([string]$Port.Name)) {
        $x = ([string]$Port.Name).ToLowerInvariant()
        return ($Targets -contains $x -or $Targets -contains ($x.Substring(2) -split '\\')[0])
    }
    # l'indirizzo vero comanda: il nome puo' essere rimasto quello di una stampante precedente
    $addr = Get-DuckAddress ([string]$Port.PrinterHostAddress)
    if ($addr) { return ($Targets -contains $addr) }
    if (-not $Port.Name) { return $false }
    return ($Targets -contains (Get-DuckPortHost ([string]$Port.Name)) -or $Targets -contains ([string]$Port.Name).ToLowerInvariant())
}

if ($CfgJson -eq '__LOADONLY__') { return }

$res = @{ ok = $false; message = ''; removedPrinters = @(); removedPorts = @(); log = $null }
try {
    $cfg = $CfgJson | ConvertFrom-Json
    Assert-DuckHost ([string]$cfg.Host) $env:COMPUTERNAME
    Clear-DuckStaleJobs ([string]$cfg.WorkRoot) ([string]$cfg.JobDir)
    if (-not (Get-Command Get-Printer -ErrorAction SilentlyContinue)) { throw 'Modulo PrintManagement non disponibile su questo sistema' }

    $sp = Get-Service -Name Spooler -ErrorAction SilentlyContinue
    if ($sp -and $sp.Status -ne 'Running') { Start-Service -Name Spooler; Start-Sleep -Seconds 2 }

    # destinazioni: quelle risolte dal PC operatore + i nomi scritti a mano risolti da qui (DNS puo' differire)
    $targets = New-Object System.Collections.ArrayList
    foreach ($t in @($cfg.Targets)) {
        $n = Get-DuckAddress ([string]$t)
        if ($n -and -not $targets.Contains($n)) { [void]$targets.Add($n) }
    }
    foreach ($t in @($cfg.ResolveNames)) {
        if (-not $t) { continue }
        try {
            foreach ($a in [System.Net.Dns]::GetHostAddresses([string]$t)) {
                if ($a.AddressFamily -eq 'InterNetwork' -and -not $targets.Contains($a.ToString())) { [void]$targets.Add($a.ToString()) }
            }
        } catch { }
    }
    $targets = [string[]]$targets.ToArray()

    $ports = @(Get-PrinterPort -ErrorAction SilentlyContinue)
    if ($cfg.RemoveAllNetwork) {
        # come lo script originale: solo porte di rete; PDF/XPS/OneNote/USB restano dove sono
        $match = @($ports | Where-Object { $_.Description -like '*TCP/IP*' -or $_.PrinterHostAddress -or $_.Name -match '^(https?|ipps?)://' -or $_.Name -like 'WSD*' -or (Test-DuckShare $_.Name) })
        L "Rimozione di tutte le stampanti di rete: $($match.Count) porte di rete"
    } else {
        if ($targets.Count -eq 0) { throw 'Nessun indirizzo stampante indicato' }
        $match = @($ports | Where-Object { Test-DuckPortMatch $_ $targets })
        L ("Indirizzi cercati: {0} -> porte trovate: {1}" -f ($targets -join ', '), (($match | ForEach-Object { $_.Name }) -join ', '))
    }
    $portNames = @($match | ForEach-Object { $_.Name })

    foreach ($p in @(Get-Printer -ErrorAction SilentlyContinue | Where-Object { $portNames -contains $_.PortName })) {
        $done = $false
        try { Remove-Printer -Name $p.Name; $done = $true }
        catch {
            L "Remove-Printer '$($p.Name)' fallito: $($_.Exception.Message) - provo printui /dl"
            $pr = Start-Process rundll32.exe -ArgumentList "printui.dll,PrintUIEntry /dl /n `"$($p.Name)`" /q" -Wait -PassThru -WindowStyle Hidden
            $done = -not (Get-Printer -Name $p.Name -ErrorAction SilentlyContinue)
        }
        if ($done) { $res.removedPrinters += $p.Name; L "Rimossa stampante '$($p.Name)' (porta $($p.PortName))" }
    }

    if ($cfg.RemovePorts) {
        Start-Sleep -Seconds 1
        $stillUsed = @(Get-Printer -ErrorAction SilentlyContinue | ForEach-Object { $_.PortName })
        foreach ($pn in $portNames) {
            if ($stillUsed -contains $pn) { L "Porta $pn ancora in uso: lasciata"; continue }
            try { Remove-PrinterPort -Name $pn; $res.removedPorts += $pn }
            catch {
                # porta "occupata" dallo spooler: riavvio e secondo tentativo
                try { Restart-Service Spooler -Force; Start-Sleep -Seconds 2; Remove-PrinterPort -Name $pn; $res.removedPorts += $pn }
                catch { L "Porta $pn non rimossa: $($_.Exception.Message)" }
            }
        }
    }

    if ($cfg.RestartSetPrt) {
        $root = @($cfg.SetPrtPaths | Where-Object { Test-Path -LiteralPath $_ }) | Select-Object -First 1
        if ($root) {
            $bat = Join-Path $root ([string]$cfg.SetPrtBatch)
            if (Test-Path -LiteralPath $bat) {
                if ($cfg.SetPrtProcess) { Get-Process -Name ([string]$cfg.SetPrtProcess) -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue }
                $cs = Get-CimInstance Win32_ComputerSystem -ErrorAction SilentlyContinue
                if ($cs -and $cs.UserName) {
                    $name = 'DuckPM_SetPrt'
                    try { Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue } catch { }
                    $principal = New-ScheduledTaskPrincipal -UserId $cs.UserName -LogonType Interactive -RunLevel Highest
                    $action = New-ScheduledTaskAction -Execute 'cmd.exe' -Argument "/c `"$bat`""
                    Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -TaskPath '\' -Force | Out-Null
                    Start-ScheduledTask -TaskName $name
                    Start-Sleep -Seconds 5
                    Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue
                    L "set_prt rilanciato per $($cs.UserName)"
                }
            }
        }
    }

    $res.ok = $true
    if ($res.removedPrinters.Count -eq 0 -and $portNames.Count -eq 0) {
        $res.message = 'Nessuna stampante collegata agli indirizzi indicati (niente da rimuovere)'
    } else {
        $res.message = "Rimosse $($res.removedPrinters.Count) stampanti e $($res.removedPorts.Count) porte"
        if ($res.removedPrinters.Count -gt 0) { $res.message += ': ' + ($res.removedPrinters -join ', ') }
    }
} catch {
    $res.ok = $false
    $res.message = $_.Exception.Message
    L "ERRORE: $($_.Exception.Message)"
}
$res.log = @($Script:DuckLog)
return ($res | ConvertTo-Json -Depth 5 -Compress)
