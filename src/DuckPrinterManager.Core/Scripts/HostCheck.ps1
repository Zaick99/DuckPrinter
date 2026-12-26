# =====================================================================================
#  Controllo di UN PC, in sola lettura (eseguito sul PC dell'operatore): con ogni account prova
#  gli stessi accessi che usera' un task e legge stato dello spooler e stampanti installate.
#  Esito: ##RESULT|{ accounts: [ { who, kind, smb, winrm, wmi, badPassword } ], info: {...} | null }
#  smb/winrm/wmi: '' = riuscito, altrimenti il motivo (null = non provato).
# =====================================================================================
. (Join-Path $PSScriptRoot 'Common.ps1')

$BadPasswordPattern = 'Logon failure|nome utente o la password|nome utente o password|user name or password|unknown user name|password di rete|network password|0x8007052E|account.*(bloccato|locked)'
function Test-BadPassword([string]$m) { return ($m -match $BadPasswordPattern -and $m -notmatch 'possibili cause|cause possibili|possible causes') }

# eseguito sul PC (Windows PowerShell 5.1)
$InfoBlock = {
    $os = Get-CimInstance Win32_OperatingSystem
    $cs = Get-CimInstance Win32_ComputerSystem
    $id = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    $ports = @{}
    Get-PrinterPort -ErrorAction SilentlyContinue | ForEach-Object { $ports[$_.Name] = [string]$_.PrinterHostAddress }
    @{
        name     = $env:COMPUTERNAME
        os       = "$($os.Caption) $($os.Version)"
        user     = [string]$cs.UserName
        admin    = $id.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
        spooler  = [string](Get-Service Spooler).Status
        freeGb   = [math]::Round((Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='$($os.SystemDrive)'").FreeSpace / 1GB, 1)
        reboot   = (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending')
        printers = @(Get-Printer -ErrorAction SilentlyContinue | ForEach-Object {
            @{ name = $_.Name; driver = $_.DriverName; port = $_.PortName; address = [string]$ports[$_.PortName] } })
    } | ConvertTo-Json -Depth 4 -Compress
}

try {
    $in = Read-DuckInput
    $h = [string]$in.Host
    $me = "$([Environment]::UserDomainName)\$([Environment]::UserName)"
    $accounts = @()
    $info = $null

    foreach ($c in @($in.Creds)) {
        $cred = New-DuckCredential $c
        $r = @{ who = $(if ($cred) { $cred.UserName } else { "$me (Windows)" }); kind = $(if ($cred) { 'ad' } else { 'windows' })
                smb = $null; winrm = $null; wmi = $null; badPassword = $false }
        $accounts += $r
        $credArg = @{}; if ($cred) { $credArg['Credential'] = $cred }

        # SMB
        $unc = "\\$h\C`$"
        try {
            if ($cred) {
                $d = New-PSDrive -Name ('DC' + [guid]::NewGuid().ToString('N').Substring(0, 6)) -PSProvider FileSystem -Root $unc @credArg -ErrorAction Stop
                Remove-PSDrive -Name $d.Name -Force -ErrorAction SilentlyContinue
            } else { $null = Get-Item -LiteralPath $unc -Force -ErrorAction Stop }
            $r.smb = ''
        } catch { $r.smb = (Get-DuckInnerError $_).Message }
        if ($cred -and $r.smb -and (Test-BadPassword $r.smb)) { $r.badPassword = $true; continue }

        # WinRM
        $s = $null
        try {
            $s = New-PSSession -ComputerName $h -SessionOption (New-PSSessionOption -OpenTimeout 15000 -OperationTimeout 60000 -NoMachineProfile) @credArg -ErrorAction Stop
            $json = Invoke-Command -Session $s -ScriptBlock $InfoBlock -ErrorAction Stop
            $r.winrm = ''
            if (-not $info) { $info = $json | ConvertFrom-Json }
        } catch { $r.winrm = (Get-DuckInnerError $_).Message }
        finally { if ($s) { Remove-PSSession $s -ErrorAction SilentlyContinue } }
        if ($r.winrm -eq '') { continue }
        if ($cred -and (Test-BadPassword $r.winrm)) { $r.badPassword = $true; continue }

        # WMI/DCOM: solo se WinRM non va, come nei task
        $cs = $null
        try {
            $cs = New-CimSession -ComputerName $h -SessionOption (New-CimSessionOption -Protocol Dcom) @credArg -OperationTimeoutSec 30 -ErrorAction Stop
            $os = Get-CimInstance -CimSession $cs -ClassName Win32_OperatingSystem -ErrorAction Stop
            $r.wmi = ''
            if (-not $info) {
                $spool = Get-CimInstance -CimSession $cs -ClassName Win32_Service -Filter "Name='Spooler'"
                $info = @{
                    name = [string]$os.CSName
                    os = "$($os.Caption) $($os.Version)"; user = [string](Get-CimInstance -CimSession $cs -ClassName Win32_ComputerSystem).UserName
                    admin = $true; spooler = [string]$spool.State; reboot = $false
                    freeGb = [math]::Round((Get-CimInstance -CimSession $cs -ClassName Win32_LogicalDisk -Filter "DeviceID='$($os.SystemDrive)'").FreeSpace / 1GB, 1)
                    printers = @(Get-CimInstance -CimSession $cs -ClassName Win32_Printer | ForEach-Object {
                        @{ name = $_.Name; driver = $_.DriverName; port = $_.PortName; address = '' } })
                }
            }
        } catch { $r.wmi = (Get-DuckInnerError $_).Message }
        finally { if ($cs) { Remove-CimSession $cs -ErrorAction SilentlyContinue } }
    }
    Write-DuckResult @{ accounts = @($accounts); info = $info }
} catch {
    Write-DuckResult @{ error = (Get-DuckInnerError $_).Message; accounts = @(); info = $null }
}
