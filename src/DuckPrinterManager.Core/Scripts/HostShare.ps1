# =====================================================================================
#  Stampanti di UN PC da condividere (eseguito sul PC dell'operatore).
#    Action = list  : legge le stampanti installate e se sono condivise (sola lettura)
#    Action = share : attiva la condivisione di UNA stampante; se lo e' gia' non tocca nulla
#  Stessa cascata dei task: account in ordine (null = utente Windows), per ognuno WinRM poi DCOM.
#  Esito: ##RESULT|{ name, printers: [...] } oppure { name, shareName, already }
#         con account ('ad'|'windows') e badPassword; in errore { error, denied, badPassword }.
# =====================================================================================
. (Join-Path $PSScriptRoot 'Common.ps1')

$BadPasswordPattern = 'Logon failure|nome utente o la password|nome utente o password|user name or password|unknown user name|password di rete|network password|0x8007052E|account.*(bloccato|locked)'
function Test-BadPassword([string]$m) { return ($m -match $BadPasswordPattern -and $m -notmatch 'possibili cause|cause possibili|possible causes') }
$DeniedPattern = 'Accesso negato|Access is denied|Access denied|0x80070005|E_ACCESSDENIED|Logon failure|user name or password|nome utente o la password'

# Blocco unico per i due trasporti: via WinRM gira sul PC ($Cim nullo), via DCOM gira qui con una sessione CIM.
$Work = {
    param([string]$Action, [string]$Expected, [string]$Printer, [string]$ShareName, $Cim)
    $ErrorActionPreference = 'Stop'
    $c = @{}; if ($Cim) { $c['CimSession'] = $Cim }
    $name = [string](Get-CimInstance @c -ClassName Win32_ComputerSystem).Name

    if ($Action -eq 'list') {
        $svc = Get-CimInstance @c -ClassName Win32_Service -Filter "Name='Spooler'"
        if ($svc.State -ne 'Running') { throw "PCSTATE:Lo spooler di stampa non e' attivo su $name" }
        $list = @(Get-CimInstance @c -ClassName Win32_Printer | ForEach-Object {
            @{ name = [string]$_.Name; driver = [string]$_.DriverName; port = [string]$_.PortName
               shared = [bool]$_.Shared; shareName = [string]$_.ShareName } })
        $used = @(Get-CimInstance @c -ClassName Win32_Share | ForEach-Object { [string]$_.Name })
        return (@{ name = $name; printers = $list; used = $used } | ConvertTo-Json -Depth 4 -Compress)
    }

    # il PC deve essere ancora quello di cui si e' letto l'elenco
    if ($Expected -and $name -ne $Expected) { throw "PCSTATE:Risponde il PC $name invece di ${Expected}: nessuna modifica fatta" }
    $all = @(Get-CimInstance @c -ClassName Win32_Printer)
    $p = $all | Where-Object { $_.Name -eq $Printer } | Select-Object -First 1
    if (-not $p) { throw "PCSTATE:La stampante '$Printer' non c'e' piu' su $name" }
    if ($p.Shared -and $p.ShareName) { return (@{ name = $name; shareName = [string]$p.ShareName; already = $true } | ConvertTo-Json -Compress) }

    $busy = @($all | Where-Object { $_.Shared -and $_.ShareName -eq $ShareName }).Count
    $busy += @(Get-CimInstance @c -ClassName Win32_Share | Where-Object { $_.Name -eq $ShareName }).Count
    if ($busy) { throw "PCSTATE:Su $name esiste gia' una condivisione '$ShareName': scegli un altro nome" }

    # senza il servizio Server la condivisione risulta attiva ma nessuno la raggiunge
    $srv = Get-CimInstance @c -ClassName Win32_Service -Filter "Name='LanmanServer'"
    if ($srv -and $srv.State -ne 'Running') {
        if ($srv.StartMode -eq 'Disabled') { [void](Invoke-CimMethod -InputObject $srv -MethodName ChangeStartMode -Arguments @{ StartMode = 'Automatic' }) }
        $rc = (Invoke-CimMethod -InputObject $srv -MethodName StartService).ReturnValue
        if ($rc -ne 0 -and $rc -ne 10) { throw "PCSTATE:Il servizio Server (condivisione file e stampanti) non parte su $name (codice $rc)" }
    }

    $why = ''
    try { Set-CimInstance -InputObject $p -Property @{ Shared = $true; ShareName = $ShareName } } catch { $why = $_.Exception.Message }
    $read = { @(Get-CimInstance @c -ClassName Win32_Printer) | Where-Object { $_.Name -eq $Printer } | Select-Object -First 1 }
    $now = & $read
    if (-not $now.Shared -and (Get-Command Set-Printer -ErrorAction SilentlyContinue)) {
        try { Set-Printer @c -Name $Printer -Shared $true -ShareName $ShareName } catch { $why = $_.Exception.Message }
        $now = & $read
    }
    if (-not $now.Shared) { throw "Condivisione di '$Printer' non attivata: $why" }
    return (@{ name = $name; shareName = [string]$now.ShareName; already = $false } | ConvertTo-Json -Compress)
}

$out = @{ error = ''; denied = $false; badPassword = $false; account = '' }
try {
    $in = Read-DuckInput
    $h = [string]$in.Host
    $workArgs = @([string]$in.Action, [string]$in.Expected, [string]$in.Printer, [string]$in.ShareName)
    $me = "$([Environment]::UserDomainName)\$([Environment]::UserName)"
    $errors = @(); $done = $null; $stop = $false

    foreach ($a in @($in.Creds)) {
        $cred = New-DuckCredential $a
        $who = if ($cred) { $cred.UserName } else { "$me (Windows)" }
        $credArg = @{}; if ($cred) { $credArg['Credential'] = $cred }
        foreach ($t in 'WinRM', 'WMI/DCOM') {
            $s = $null
            try {
                if ($t -eq 'WinRM') {
                    $s = New-PSSession -ComputerName $h -SessionOption (New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 90000 -NoMachineProfile) @credArg -ErrorAction Stop
                    $raw = Invoke-Command -Session $s -ScriptBlock $Work -ArgumentList $workArgs -ErrorAction Stop
                } else {
                    $s = New-CimSession -ComputerName $h -SessionOption (New-CimSessionOption -Protocol Dcom) @credArg -OperationTimeoutSec 60 -ErrorAction Stop
                    $raw = & $Work $workArgs[0] $workArgs[1] $workArgs[2] $workArgs[3] $s
                }
                $done = @($raw | Where-Object { $_ -is [string] }) | Select-Object -Last 1 | ConvertFrom-Json
                $out.account = $(if ($cred) { 'ad' } else { 'windows' })
                Write-DuckLog 'INFO' "Collegato a $h via $t come $who"
                break
            } catch {
                $m = (Get-DuckInnerError $_).Message
                # il PC ha risposto e dice che cosa non va: un altro account o trasporto darebbe lo stesso
                if ($m -match 'PCSTATE:(.+)$') { $errors = @($matches[1]); $stop = $true; $out.denied = $false; break }
                Write-DuckLog 'WARN' "$t come ${who}: $m"
                $errors += "$t come ${who}: $m"
                if ($m -match $DeniedPattern) { $out.denied = $true }
                if ($cred -and (Test-BadPassword $m)) { $out.badPassword = $true; $out.denied = $true; break }
            } finally {
                if ($s) { if ($t -eq 'WinRM') { Remove-PSSession $s -ErrorAction SilentlyContinue } else { Remove-CimSession $s -ErrorAction SilentlyContinue } }
            }
        }
        if ($done -or $stop) { break }
    }
    if ($done) { foreach ($x in $done.PSObject.Properties) { $out[$x.Name] = $x.Value }; $out.denied = $false }
    else { $out.error = ($errors -join ' | ') }
} catch { $out.error = (Get-DuckInnerError $_).Message }
Write-DuckResult $out
