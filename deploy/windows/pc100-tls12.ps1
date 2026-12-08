# pc100: let Linux clients (the k3s nodes) log in to SQL Server 2012 over TLS 1.2.
#
# Run on pc100 in an elevated PowerShell:
#   powershell -ExecutionPolicy Bypass -File pc100-tls12.ps1          # check only, changes nothing
#   powershell -ExecutionPolicy Bypass -File pc100-tls12.ps1 -Apply   # enable TLS 1.2 in Schannel
#
# It does NOT install SQL Server 2012 SP4: download it from Microsoft (KB4018073), back up the
# Carnaval database first, install it, then run this script again. A reboot is needed after -Apply.
# TLS 1.0/1.1 are left enabled: older clients (IIS API fallback, tools) keep working.
param([switch]$Apply, [string]$Instance = "SQL2012")

$ErrorActionPreference = "Stop"
$os = Get-CimInstance Win32_OperatingSystem
Write-Host "Windows: $($os.Caption) $($os.Version)"

# SQL Server version from the registry (no login needed).
$names = Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\Instance Names\SQL" -ErrorAction SilentlyContinue
if (-not $names -or -not $names.$Instance) {
    Write-Warning "Instance '$Instance' not found. Instances: $(($names.PSObject.Properties | ? Name -notlike 'PS*').Name -join ', ')"
} else {
    $id = $names.$Instance
    $setup = Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$id\Setup"
    $v = [version]$setup.PatchLevel
    Write-Host "SQL Server ($Instance): $($setup.Edition) $v"
    # 11.0.7001 = 2012 SP4 (includes TLS 1.2). 11.0.6020+ (SP3 + TLS update) also works.
    if ($v.Major -eq 11 -and $v -lt [version]"11.0.6020") {
        Write-Warning "No TLS 1.2 support in this build: install SQL Server 2012 SP4 (KB4018073)."
    } elseif ($v.Major -eq 11) {
        Write-Host "SQL Server build supports TLS 1.2."
    }
    $tcp = Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\Microsoft SQL Server\$id\MSSQLServer\SuperSocketNetLib\Tcp\IPAll" -ErrorAction SilentlyContinue
    if ($tcp) { Write-Host "TCP IPAll: fixed port '$($tcp.TcpPort)', dynamic '$($tcp.TcpDynamicPorts)'" }
}

# Schannel: TLS 1.2 server side.
$base = "HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\TLS 1.2"
foreach ($side in "Server", "Client") {
    $k = Get-ItemProperty "$base\$side" -ErrorAction SilentlyContinue
    $state = if (-not $k) { "not set (default: on for 2012+/8+, OFF for 2008 R2/7)" }
             else { "Enabled=$($k.Enabled) DisabledByDefault=$($k.DisabledByDefault)" }
    Write-Host "Schannel TLS 1.2 $side`: $state"
    if ($Apply) {
        New-Item -Path "$base\$side" -Force | Out-Null
        New-ItemProperty -Path "$base\$side" -Name Enabled -Value 1 -PropertyType DWord -Force | Out-Null
        New-ItemProperty -Path "$base\$side" -Name DisabledByDefault -Value 0 -PropertyType DWord -Force | Out-Null
        Write-Host "  -> TLS 1.2 $side enabled"
    }
}
if ($Apply) { Write-Host "Done. Reboot pc100, then repeat the sqlcmd test from linjack (deploy/k8s/README.md, question 5)." }
