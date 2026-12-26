# =====================================================================================
#  Orchestratore di UN task su UN host (eseguito sul PC dell'operatore).
#  Account in cascata (Creds: null = utente Windows corrente, poi/prima le credenziali AD):
#  si passa all'account successivo se nessun trasporto ha potuto eseguire il payload e almeno
#  uno ha ricevuto "accesso negato" (la rete funziona, mancano i permessi).
#  Trasporti in cascata, per ogni account:
#    file driver : UN solo zip (preparato dall'app) via SMB (\\host\C$) -> WinRM -ToSession;
#                  estratto sul PC in una cartella temporanea corta, rimossa a fine operazione
#    esecuzione  : WinRM Invoke-Command  ->  WMI/DCOM Win32_Process.Create (+ file su SMB)
#  Il payload (RemoteDeploy/RemoteRemove) a sua volta prova piu' metodi per driver, porta,
#  stampante. Esito: ##RESULT|{ status: ok|offline|error, message, transport }
# =====================================================================================
. (Join-Path $PSScriptRoot 'Common.ps1')

# account: quello che ha concluso il lavoro ('ad' | 'windows'), ricordato per il prossimo task
$result = @{ status = 'error'; message = ''; transport = ''; account = ''; denied = $false; badPassword = $false }

# "Accesso negato" in tutte le lingue/forme con cui arriva da WinRM, SMB e DCOM
$DeniedPattern = 'Accesso negato|Access is denied|Access denied|0x80070005|E_ACCESSDENIED|Errore di accesso|Logon failure|nome utente o la password|user name or password|unknown user name|non e'' stato possibile autenticare|account.*(disabilitato|disabled|bloccato|locked)'

function Test-Denied([string]$m) { return ($m -match $DeniedPattern) }

# Password errata o account bloccato: insistere con gli altri trasporti brucerebbe altri tentativi e
# puo' bloccare l'account. Escluso il messaggio Kerberos di WinRM, che cita "nome utente o password"
# solo come una delle cause possibili anche quando il PC non e' nel dominio.
$BadPasswordPattern = 'Logon failure|nome utente o la password|nome utente o password|user name or password|unknown user name|password di rete|network password|0x8007052E|account.*(bloccato|locked)'
function Test-BadPassword([string]$m) { return ($m -match $BadPasswordPattern -and $m -notmatch 'possibili cause|cause possibili|possible causes') }

try {
    $in   = Read-DuckInput
    $h    = [string]$in.Host
    $timeoutSec = [int]$in.TimeoutSec
    if ($timeoutSec -lt 60) { $timeoutSec = 900 }

    $root    = ([string]$in.RemoteDir).TrimEnd('\')
    if ($root -notmatch '^([A-Za-z]):(\\.*)?$') { throw "RemoteDir deve essere un percorso locale (es. C:\Windows\Temp\DuckPM): $root" }
    $driveLetter = $matches[1]; $rest = $matches[2]
    if (-not $rest) { throw "RemoteDir deve essere una cartella, non la radice del disco: $root" }

    $isDeploy = ($in.Action -eq 'deploy')
    $cfg = $null
    if ($isDeploy) { $cfg = $in.Deploy } else { $cfg = $in.Remove }

    # compatibilita': vecchio formato con un solo Cred
    $credList = @()
    if ($in.PSObject.Properties['Creds']) { $credList = @($in.Creds) }
    elseif ($in.PSObject.Properties['Cred']) { $credList = @($in.Cred) }
    if ($credList.Count -eq 0) { $credList = @($null) }

    $me = "$([Environment]::UserDomainName)\$([Environment]::UserName)"

    function Read-PayloadResult($raw) {
        $text = @($raw | Where-Object { $_ -is [string] -and $_.TrimStart().StartsWith('{') }) | Select-Object -Last 1
        if (-not $text) { throw "il payload non ha restituito un risultato: $(@($raw) -join ' ')" }
        $r = $text | ConvertFrom-Json
        foreach ($l in @($r.log)) { Write-DuckLog 'DEBUG' "  [$h] $l" }
        return $r
    }

    # Rimozione robusta di una cartella: toglie sola lettura/nascosto/sistema (frequenti nei
    # pacchetti driver), riprova se un file e' ancora aperto, poi ripiega su "rd /s /q".
    # Gira sia in locale (percorso UNC) sia sul PC remoto (Invoke-Command): solo cmdlet di base.
    $RemoveTreeBlock = {
        param([string]$Path)
        if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return $true }
        for ($i = 0; $i -lt 4; $i++) {
            try {
                Get-ChildItem -LiteralPath $Path -Recurse -Force -ErrorAction SilentlyContinue |
                    ForEach-Object { try { $_.Attributes = 'Normal' } catch { } }
                Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop
            } catch { Start-Sleep -Seconds 2 }
            if (-not (Test-Path -LiteralPath $Path)) { return $true }
        }
        & cmd.exe /c "rd /s /q `"$Path`"" 2>$null | Out-Null
        return -not (Test-Path -LiteralPath $Path)
    }

    # Cartella del job: nome casuale, creata ora e gia' con i permessi ai soli SYSTEM e Administrators.
    # C:\Windows\Temp e' scrivibile da ogni utente: dentro una cartella comune un utente del PC potrebbe
    # prepararla prima e sostituire driver o script, che qui girano da amministratore.
    # Gira sia in locale (percorso UNC, anche PowerShell 7) sia sul PC remoto (5.1).
    $NewJobBlock = {
        param([string]$Path, [string]$Id)
        $parent = [System.IO.Path]::GetDirectoryName($Path)
        if (-not [System.IO.Directory]::Exists($parent)) { [void][System.IO.Directory]::CreateDirectory($parent) }
        if ([System.IO.Directory]::Exists($Path) -or [System.IO.File]::Exists($Path)) { throw "$Path esiste gia'" }
        $make = {
            param([bool]$WithOwner)
            $sec = New-Object System.Security.AccessControl.DirectorySecurity
            $sec.SetAccessRuleProtection($true, $false)
            foreach ($sid in 'S-1-5-18', 'S-1-5-32-544') {
                $who = New-Object System.Security.Principal.SecurityIdentifier($sid)
                $sec.AddAccessRule((New-Object System.Security.AccessControl.FileSystemAccessRule($who, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
                if ($WithOwner -and $sid -eq 'S-1-5-32-544') { $sec.SetOwner($who) }
            }
            if ($PSVersionTable.PSVersion.Major -ge 6) { [void][System.IO.FileSystemAclExtensions]::CreateDirectory($sec, $Path) }
            else { [void][System.IO.Directory]::CreateDirectory($Path, $sec) }
        }
        # proprietario Administrators: e' cio' che poi autorizza la pulizia; se l'account non puo' assegnarlo, senza
        try { & $make $true } catch { & $make $false }
        [System.IO.File]::WriteAllText("$Path\.duckpm", $Id)
    }

    # ================================================================ un tentativo completo con UN account
    function Invoke-Attempt($credIn) {
        $cred    = New-DuckCredential $credIn
        $who     = if ($cred) { $cred.UserName } else { "$me (Windows)" }
        # nome corto: i pacchetti driver (Canon...) hanno cartelle profonde e Windows PowerShell 5.1
        # sul PC remoto non va oltre 260 caratteri. Il file .duckpm marca le cartelle nostre.
        $jobId   = [guid]::NewGuid().ToString('N').Substring(0, 8)
        $jobDir  = "$root-$jobId"                           # percorso visto dal PC remoto
        Write-DuckLog 'DEBUG' "Cartella temporanea sul PC: $jobDir (task $($in.TaskId))"
        $att = @{ ok = $false; final = $null; transport = ''; errors = @(); ran = $false; denied = $false; payloadDenied = $false; badPassword = $false; who = $who }
        $drive = $null; $session = $null; $smbRoot = $null; $smbError = ''
        $script:driverSent = $false   # lo zip e' gia' nella cartella del job
        $script:jobCreated = $false   # la cartella sul PC esiste solo se SMB o WinRM sono arrivati a crearla

        Write-DuckLog 'INFO' "Account: $who"
        try {
            # ------------------------------------------------------------ SMB (share amministrativa)
            try {
                $unc = "\\$h\$driveLetter`$"
                if ($cred) {
                    $dn = 'DK' + ([guid]::NewGuid().ToString('N').Substring(0, 6))
                    $drive = New-PSDrive -Name $dn -PSProvider FileSystem -Root $unc -Credential $cred -ErrorAction Stop
                    $smbRoot = "$($dn):$rest"
                } else {
                    if (-not (Test-Path -LiteralPath $unc)) { throw "share $unc non accessibile (accesso negato o share amministrative disattivate)" }
                    $smbRoot = "$unc$rest"
                }
                & $NewJobBlock "$unc$rest-$jobId" ([string]$in.TaskId)
                $script:jobCreated = $true
                Write-DuckLog 'DEBUG' "SMB: $unc accessibile"
            } catch {
                $smbRoot = $null
                $smbError = (Get-DuckInnerError $_).Message
                if (Test-Denied $smbError) { $att.denied = $true }
                # la password rifiutata e' anche un "accesso negato": si passa comunque all'altro account
                if ($cred -and (Test-BadPassword $smbError)) { $att.badPassword = $true; $att.denied = $true; $att.errors += "SMB: $smbError" }
                if ($att.badPassword) { Write-DuckLog 'WARN' "Password rifiutata per ${who}: non insisto con gli altri metodi ($smbError)" }
                else { Write-DuckLog 'WARN' "SMB non disponibile ($smbError): provo solo WinRM" }
            }

            function New-RemoteConfigJson {
                $o = @{}
                foreach ($p in $cfg.PSObject.Properties) { $o[$p.Name] = $p.Value }
                [void]$o.Remove('LocalDriverZip')
                $o['Host'] = $h; $o['WorkRoot'] = $root; $o['JobDir'] = $jobDir
                if ($isDeploy) { $o['DriverDir'] = "$jobDir\d"; $o['DriverZip'] = "$jobDir\d.zip" }
                $o['TaskId'] = [string]$in.TaskId
                return ($o | ConvertTo-Json -Depth 6 -Compress)
            }

            $zipLocal = [string]$cfg.LocalDriverZip
            function Send-DriverViaSmb {
                if (-not $isDeploy -or $script:driverSent) { return }
                Copy-Item -LiteralPath $zipLocal -Destination "$unc$rest-$jobId\d.zip" -Force
                $script:driverSent = $true
                Write-DuckLog 'INFO' ("Driver inviato via SMB ({0:N1} MB)" -f ((Get-Item -LiteralPath $zipLocal).Length / 1MB))
            }

            # ------------------------------------------------------------ trasporto 1: WinRM
            function Invoke-ViaWinRM {
                $so = New-PSSessionOption -OpenTimeout 20000 -OperationTimeout ($timeoutSec * 1000) -NoMachineProfile
                $p = @{ ComputerName = $h; SessionOption = $so; ErrorAction = 'Stop' }
                if ($cred) { $p['Credential'] = $cred }
                $script:session = New-PSSession @p
                if (-not $smbRoot -and -not $script:jobCreated) {
                    Invoke-Command -Session $script:session -ScriptBlock $NewJobBlock -ArgumentList $jobDir, ([string]$in.TaskId)
                    $script:jobCreated = $true
                }
                if ($isDeploy -and -not $script:driverSent) {
                    # driver gia' installato (altra stampante dello stesso modello): inutile inviare centinaia di MB
                    $present = $false
                    try {
                        $present = Invoke-Command -Session $script:session -ArgumentList ([string]$cfg.DriverName) -ScriptBlock {
                            param($n) [bool](Get-PrinterDriver -Name $n -ErrorAction SilentlyContinue)
                        }
                    } catch { }
                    if ($present -eq $true) { Write-DuckLog 'INFO' "Driver gia' presente sul PC: non serve inviarlo" }
                    else {
                        if ($smbRoot) { try { Send-DriverViaSmb } catch { Write-DuckLog 'WARN' "Copia SMB fallita: $($_.Exception.Message)" } }
                        if (-not $script:driverSent) {
                            Write-DuckLog 'INFO' 'Invio del driver via WinRM (Copy-Item -ToSession, un solo file)'
                            Copy-Item -LiteralPath $zipLocal -Destination "$jobDir\d.zip" -ToSession $script:session -Force
                            $script:driverSent = $true
                        }
                    }
                }
                $raw = Invoke-Command -Session $script:session -ScriptBlock ([scriptblock]::Create([string]$in.PayloadText)) -ArgumentList (New-RemoteConfigJson)
                return Read-PayloadResult $raw
            }

            # ------------------------------------------------------------ trasporto 2: WMI/DCOM
            function Invoke-ViaWmi {
                if (-not $smbRoot) { throw "WMI richiede la share amministrativa per scambiare i file, che non e' disponibile: $smbError" }
                $enc = New-Object System.Text.UTF8Encoding($true)
                $smbJob = "$unc$rest-$jobId"
                Send-DriverViaSmb
                [System.IO.File]::WriteAllText($smbJob + '\payload.ps1', [string]$in.PayloadText, $enc)
                [System.IO.File]::WriteAllText($smbJob + '\cfg.json', (New-RemoteConfigJson), $enc)
                $runner = @"
`$ErrorActionPreference = 'Stop'
try {
    `$sb  = [scriptblock]::Create([System.IO.File]::ReadAllText('$jobDir\payload.ps1'))
    `$out = & `$sb ([System.IO.File]::ReadAllText('$jobDir\cfg.json'))
    `$txt = @(`$out | Where-Object { `$_ -is [string] }) | Select-Object -Last 1
} catch { `$txt = (@{ ok = `$false; message = `$_.Exception.Message; log = @() } | ConvertTo-Json -Compress) }
[System.IO.File]::WriteAllText('$jobDir\result.tmp', [string]`$txt, (New-Object System.Text.UTF8Encoding(`$false)))
Move-Item '$jobDir\result.tmp' '$jobDir\result.json' -Force
"@
                [System.IO.File]::WriteAllText($smbJob + '\run.ps1', $runner, $enc)

                $so = New-CimSessionOption -Protocol Dcom
                $p = @{ ComputerName = $h; SessionOption = $so; ErrorAction = 'Stop' }
                if ($cred) { $p['Credential'] = $cred }
                $cs = New-CimSession @p
                try {
                    $cmd = "powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$jobDir\run.ps1`""
                    $r = Invoke-CimMethod -CimSession $cs -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $cmd }
                    if ($r.ReturnValue -ne 0) { throw "Win32_Process.Create ha restituito $($r.ReturnValue)" }
                    Write-DuckLog 'DEBUG' "WMI: processo remoto avviato (PID $($r.ProcessId)), attendo l'esito"
                } finally { Remove-CimSession $cs -ErrorAction SilentlyContinue }

                $resFile = "$smbJob\result.json"
                $deadline = (Get-Date).AddSeconds($timeoutSec)
                while ((Get-Date) -lt $deadline) {
                    if (Test-Path -LiteralPath $resFile) { return Read-PayloadResult (Get-Content -LiteralPath $resFile -Raw) }
                    Start-Sleep -Seconds 3
                }
                throw "WMI: nessun esito entro $timeoutSec secondi"
            }

            # ------------------------------------------------------------ cascata dei trasporti
            foreach ($t in @('WinRM', 'WMI/DCOM')) {
                if ($att.badPassword) { break }
                try {
                    Write-DuckLog 'INFO' "Esecuzione remota via $t"
                    if ($t -eq 'WinRM') { $r = Invoke-ViaWinRM } else { $r = Invoke-ViaWmi }
                    $att.final = $r
                    $att.transport = $t
                    $att.ran = $true              # il payload e' partito: l'account va bene
                    if ($r.ok) { $att.ok = $true; break }
                    $att.errors += "${t}: $($r.message)"
                    # entrato ma senza diritti di amministratore: l'altro account puo' riuscire
                    if (Test-Denied ([string]$r.message)) { $att.payloadDenied = $true; $att.denied = $true }
                    Write-DuckLog 'WARN' "$t ha eseguito il payload ma l'operazione non e' riuscita: $($r.message)"
                    break                          # stesso payload, stesso esito con un altro trasporto
                } catch {
                    $msg = (Get-DuckInnerError $_).Message
                    $att.errors += "${t}: $msg"
                    Write-DuckLog 'WARN' "$t non disponibile: $msg"
                    if (Test-Denied $msg) { $att.denied = $true }
                    if ($cred -and (Test-BadPassword $msg)) { $att.badPassword = $true; $att.denied = $true }
                }
            }
        } finally {
            # cartella temporanea del job: via, a operazione conclusa (riuscita o no)
            $gone = $false
            try {
                if ($script:session) {
                    $gone = Invoke-Command -Session $script:session -ScriptBlock $RemoveTreeBlock -ArgumentList $jobDir
                } elseif ($smbRoot) {
                    # il PSDrive ancora aperto tiene valide le credenziali anche per il percorso \\host
                    $gone = & $RemoveTreeBlock "$unc$rest-$jobId"
                }
            } catch { }
            if (-not $script:jobCreated) { }   # mai creata (accesso negato): niente da togliere
            elseif ($gone) { Write-DuckLog 'DEBUG' "Cartella temporanea rimossa: $jobDir" }
            else { Write-DuckLog 'WARN' "Cartella temporanea non rimossa ora: $jobDir (verra' tolta al prossimo task su questo PC)" }
            if ($script:session) { Remove-PSSession $script:session -ErrorAction SilentlyContinue; $script:session = $null }
            if ($drive) { Remove-PSDrive -Name $drive.Name -Force -ErrorAction SilentlyContinue }
        }
        return $att
    }

    # ================================================================ cascata degli account
    $attempts = @()
    foreach ($c in $credList) {
        $a = Invoke-Attempt $c
        $attempts += $a
        if ($a.badPassword) { $result.badPassword = $true }
        if ($a.ok) { $result.account = $(if ($c) { 'ad' } else { 'windows' }) }
        if ($a.ok -or -not $a.denied -or ($a.ran -and -not $a.payloadDenied)) { break }
        Write-DuckLog 'WARN' "Accesso negato a $h per $($a.who)"
    }
    $last = $attempts[-1]

    if ($last.ok) {
        $result.status = 'ok'
        $result.transport = $last.transport
        $result.message = "$($last.final.message) [via $($last.transport) come $($last.who)]"
    } elseif ($last.denied -and (-not $last.ran -or $last.payloadDenied)) {
        $result.denied = $true
        # solo "accesso negato": il problema sono i permessi, non la rete
        $whoList = ($attempts | ForEach-Object { $_.who }) -join ', '
        $hint = if ($result.badPassword) {
            "la password dell'account AD e' stata rifiutata: se altrove funziona, il PC potrebbe non essere piu' collegato al dominio; altrimenti rifai l'accesso con la password attuale."
        } elseif ($in.LoggedIn) {
            "l'account deve essere amministratore locale del PC (gruppo Administrators, anche tramite un gruppo di dominio)."
        } else {
            "l'account deve essere amministratore locale del PC. Accedi con un account amministrativo (riquadro Accedi in alto a sinistra): il task lo usera' al prossimo tentativo."
        }
        $result.status = 'error'
        $result.message = "Accesso negato su $h con $whoList - $hint Dettagli: " + ($last.errors -join ' | ')
    } else {
        $result.status = 'error'
        $result.message = "[come $($last.who)] " + ($last.errors -join ' | ')
    }
} catch {
    $result.status = 'error'
    $result.message = (Get-DuckInnerError $_).Message
}
Write-DuckResult $result
