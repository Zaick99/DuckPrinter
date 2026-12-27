# Funzioni comuni ai payload RemoteDeploy/RemoteRemove, inserite al loro interno prima dell'invio
# (PowerShellRunner.GetScriptText). Eseguite SUL PC DI DESTINAZIONE: Windows PowerShell 5.1.
$Script:DuckLog = New-Object System.Collections.ArrayList
function L([string]$m) { [void]$Script:DuckLog.Add(('{0:HH:mm:ss} {1}' -f (Get-Date), $m)) }

# Un record DNS vecchio porta su un altro PC: meglio fermarsi che installare o togliere stampanti li'.
function Assert-DuckHost([string]$Expected, [string]$Actual) {
    if (-not $Expected -or -not $Actual) { return }
    if ($Expected -match '^[\d\.]+$' -or $Expected -match ':' -or $Expected -eq 'localhost') { return }
    $want = ($Expected -split '\.')[0]
    $have = ($Actual -split '\.')[0]
    # il nome NetBIOS si ferma a 15 caratteri
    if ($want.Length -gt 15 -and $have.Length -eq 15) { $want = $want.Substring(0, 15) }
    if ($want -ne $have) {
        throw "Il nome $Expected porta al PC ${have}: il DNS non e' aggiornato (o e' un alias). Nessuna modifica fatta"
    }
}

# Stampante condivisa da un altro PC: \\PC\condivisione
function Test-DuckShare([string]$Value) { return ($Value -match '^\\\\[^\\]+\\[^\\]+$') }

# Cartelle di job rimaste da tentativi interrotti (PC spento a meta', app chiusa): via dopo un giorno.
# C:\Windows\Temp e' scrivibile da tutti gli utenti: si toccano solo cartelle di proprieta' di
# Administrators/SYSTEM, che non siano collegamenti, e con "rd", che non segue quelli all'interno.
function Test-DuckOwned([string]$Path) {
    try {
        if ([System.IO.File]::GetAttributes($Path) -band [System.IO.FileAttributes]::ReparsePoint) { return $false }
        $sid = (Get-Acl -LiteralPath $Path).GetOwner([System.Security.Principal.SecurityIdentifier]).Value
        return ($sid -eq 'S-1-5-18' -or $sid -eq 'S-1-5-32-544')
    } catch { return $false }
}

function Clear-DuckStaleJobs([string]$WorkRoot, [string]$Current) {
    try {
        if (-not $WorkRoot) { return }
        $parent = Split-Path -Parent $WorkRoot
        $leaf = Split-Path -Leaf $WorkRoot
        $old = @(Get-ChildItem -LiteralPath $parent -Directory -Force -Filter "$leaf-*" -ErrorAction SilentlyContinue)
        # fino alla 2.0.3 i job stavano dentro la cartella di lavoro
        if ((Test-Path -LiteralPath $WorkRoot) -and (Test-DuckOwned $WorkRoot)) {
            $old += @(Get-ChildItem -LiteralPath $WorkRoot -Directory -Force -ErrorAction SilentlyContinue)
        }
        foreach ($d in $old) {
            $p = $d.FullName
            if ($p -eq $Current -or $d.LastWriteTime -gt (Get-Date).AddDays(-1)) { continue }
            if (-not (Test-DuckOwned $p) -or -not (Test-Path -LiteralPath (Join-Path $p '.duckpm'))) { continue }
            & cmd.exe /c "rd /s /q `"$p`"" 2>$null | Out-Null
            if (-not (Test-Path -LiteralPath $p)) { L "Rimossa cartella temporanea rimasta da un tentativo precedente: $p" }
        }
    } catch { }
}
