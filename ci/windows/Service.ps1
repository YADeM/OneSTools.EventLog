#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)]
    [ValidateSet('Integrity','Install','Verify','Backup','Rollback')]
    [string]$Mode,
    [string[]]$Databases
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$service = 'EventLogExporter'
$manifest = Join-Path $PSScriptRoot 'SHA256SUMS.txt'
$files = @{}
foreach ($line in (Get-Content -LiteralPath $manifest -Encoding UTF8)) {
    if ($line -notmatch '^([a-f0-9]{64})  ((?:licenses/)?[a-z0-9][a-z0-9_.-]*)$') {
        throw 'Invalid checksum manifest'
    }
    if ($files.ContainsKey($Matches[2])) {throw 'Duplicate entry'}
    $files[$Matches[2]] = $Matches[1]
}
function Get-DistributionSha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $sha = [Security.Cryptography.SHA256]::Create()
        try {
            return [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '').ToLowerInvariant()
        } finally { $sha.Dispose() }
    } finally { $stream.Dispose() }
}
function Test-Distribution([string]$Root) {
    foreach ($name in $files.Keys) {
        $path = Join-Path $Root $name
        $item = Get-Item -LiteralPath $path -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-DistributionSha256 $path) -ne $files[$name]) {
            throw "Checksum mismatch for $name"
        }
    }
    Write-Host ('Verified ' + $files.Count + ' files')
}
function New-ProtectedDirectory([string]$Path) {
    if (Test-Path -LiteralPath $Path) {throw 'Choose a clean installation or backup location'}
    $null = New-Item -ItemType Directory -Path $Path
    & icacls.exe $Path /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) {throw 'Could not restrict directory permissions'}
}
function Copy-Distribution([string]$Source, [string]$Destination) {
    New-ProtectedDirectory $Destination
    $null = New-Item -ItemType Directory -Path (Join-Path $Destination 'licenses')
    foreach ($name in (@($files.Keys) + @('SHA256SUMS.txt','appsettings.json'))) {
        $from = Join-Path $Source $name
        $to = Join-Path $Destination $name
        Copy-Item -LiteralPath $from -Destination $to
        if ((Get-DistributionSha256 $from) -ne (Get-DistributionSha256 $to)) {
            throw "Copy failed for $name"
        }
    }
    Test-Distribution $Destination
}
# Windows repeats the last action until the failure count resets.
$resetSeconds = 86400
$restartDelays = @(10000, 10000, 60000)

function Assert-ServiceRecovery {
    # Query the SCM directly. sc.exe qfailure labels depend on the Windows locale.
    if (-not ('OneSTools.ServiceRecovery' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

namespace OneSTools {
    public static class ServiceRecovery {
        [StructLayout(LayoutKind.Sequential)]
        struct FailureActions {
            public uint ResetSeconds;
            public IntPtr RebootMessage, Command;
            public uint Count;
            public IntPtr Actions;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Action {
            public int Type, Delay;
        }

        [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
        static extern bool QueryServiceConfig2W(SafeHandle service, int level,
            IntPtr buffer, int size, out int needed);

        public static void Check(SafeHandle service, int reset, int[] delays) {
            const int SERVICE_CONFIG_FAILURE_ACTIONS = 2, SC_ACTION_RESTART = 1;
            const int size = 8192; // Maximum QueryServiceConfig2 buffer.
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try {
                int needed;
                if (!QueryServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS, buffer, size, out needed))
                    throw new InvalidOperationException("QueryServiceConfig2 failed, Win32 error " +
                                                        Marshal.GetLastWin32Error());
                var policy = (FailureActions)Marshal.PtrToStructure(buffer, typeof(FailureActions));
                if (policy.ResetSeconds != reset || policy.Count != delays.Length || policy.Actions == IntPtr.Zero)
                    throw new InvalidOperationException("Unexpected service recovery policy");
                for (int i = 0; i < delays.Length; i++) {
                    var p = IntPtr.Add(policy.Actions, i * Marshal.SizeOf(typeof(Action)));
                    var action = (Action)Marshal.PtrToStructure(p, typeof(Action));
                    if (action.Type != SC_ACTION_RESTART || action.Delay != delays[i])
                        throw new InvalidOperationException("Unexpected recovery action " + (i + 1));
                }
            } finally { Marshal.FreeHGlobal(buffer); }
        }
    }
}
'@
    }
    $controller = Get-Service -Name $service
    try {
        $handle = $controller.ServiceHandle
        try { [OneSTools.ServiceRecovery]::Check($handle, $resetSeconds, $restartDelays) }
        finally { $handle.Dispose() }
    } finally { $controller.Dispose() }
    Write-Host "Verified SCM restart delays (ms) $($restartDelays -join ',') and reset (s) $resetSeconds"
}

function Read-HealthRecord([string]$Path) {
    # Allow LiveStatus to replace the file while we read a complete snapshot.
    $share = [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete
    for ($attempt = 0; ; $attempt++) {
        try {
            $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, $share)
            try {
                $reader = [IO.StreamReader]::new($stream, [Text.Encoding]::UTF8)
                try { $json = $reader.ReadToEnd() } finally { $reader.Dispose() }
            } finally { $stream.Dispose() }
            break
        } catch [IO.IOException], [UnauthorizedAccessException] {
            if ($attempt -ge 20) {throw}
            Start-Sleep -Milliseconds 50
        }
    }
    return ($json | ConvertFrom-Json)
}

function Remove-InstalledService {
    # Disable before stopping: a queued SCM restart can survive a manual stop.
    Set-Service -Name $service -StartupType Disabled
    $controller = Get-Service -Name $service
    try {
        if ($controller.Status -ne 'Stopped') {
            Stop-Service -Name $service
            $controller.WaitForStatus('Stopped',[timespan]::FromSeconds(45))
        }
    } finally { $controller.Dispose() }
    & sc.exe delete $service | Out-Null
    if ($LASTEXITCODE -ne 0) {throw 'Removal failed'}
}

Test-Distribution $PSScriptRoot
if ($Mode -eq 'Integrity') {return}
if ($env:OS -ne 'Windows_NT' -or ![Environment]::Is64BitProcess) {throw 'Use Windows x64 PowerShell'}
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {throw 'Run elevated PowerShell'}
$build = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'BUILD.json') -Raw -Encoding UTF8 | ConvertFrom-Json
if ($build.application -notin @('EventLogExporter','EventLogExportersManager')) {throw 'Unsupported application'}
$target = Join-Path $env:ProgramFiles 'OneSTools-EventLogExporter'
$exe = Join-Path $target ($build.application + '.exe')
$marker = Join-Path $target 'fork.install'
$svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='EventLogExporter'"
if ($Mode -eq 'Install') {
    if ($svc -or (Test-Path -LiteralPath $target) -or
        (Get-Process -Name EventLogExporter,EventLogExportersManager -ErrorAction SilentlyContinue)) {
        throw 'Service, installation directory or another exporter already exists'
    }
    $config = Join-Path $PSScriptRoot 'appsettings.json'
    $raw = Get-Content -LiteralPath $config -Raw -Encoding UTF8
    try { $cfg = $raw | ConvertFrom-Json -ErrorAction Stop } catch { throw 'Expected valid JSON without comments' }
    if ($raw -match 'clickhouse\.example\.invalid' -or $cfg.Exporter.StorageType -ne 1 -or
        $cfg.Exporter.CheckpointMode -notin @('Require','Validate') -or
        $cfg.Exporter.LoadArchive -ne $false -or $cfg.Exporter.HealthFolder -ne 'health') {
        throw 'Use an edited live ClickHouse configuration with health enabled'
    }
    Copy-Distribution $PSScriptRoot $target
    Set-Content -LiteralPath $marker -Value $build.build -Encoding ASCII
    $null = New-Service -Name $service -BinaryPathName ('"'+$exe+'"') -StartupType Manual
    try {
        & sc.exe config $service start= delayed-auto | Out-Null
        if ($LASTEXITCODE -ne 0) {throw 'Cannot configure delayed start'}
        $actions = ($restartDelays | ForEach-Object { "restart/$_" }) -join '/'
        & sc.exe failure $service reset= $resetSeconds actions= $actions | Out-Null
        if ($LASTEXITCODE -ne 0) {throw 'Cannot configure service recovery'}
        Start-Service -Name $service
        (Get-Service -Name $service).WaitForStatus('Running',[timespan]::FromSeconds(45))
    } catch {
        Remove-InstalledService
        throw
    }
    Write-Host 'Service started. Use Verify with the expected database names after the first events.'
    return
}
if (!$svc -or $svc.PathName -ne ('"'+$exe+'"') -or !(Test-Path -LiteralPath $marker) -or
    (Get-Content -LiteralPath $marker -Raw).Trim() -ne $build.build) {
    throw 'Expected the service installed by this exact package'
}
if ($Mode -eq 'Rollback') {
    Remove-InstalledService
    Write-Host 'Service unregistered. Protected directory and database retained.'
    return
}
Test-Distribution $target
if ($Mode -eq 'Backup') {
    $backup = Join-Path $env:ProgramFiles ('OneSTools-Backup-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
    Copy-Distribution $target $backup
    Copy-Item -LiteralPath $marker -Destination $backup
    $svc | Select-Object Name,PathName,StartName,StartMode,DelayedAutoStart |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $backup 'service.json') -Encoding UTF8
    Write-Host "Application and configuration backup in $backup. Back up ClickHouse separately."
    return
}
if (!$Databases -or $svc.State -ne 'Running') {throw 'Expected running service and -Databases list'}
$registry = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service"
if ($registry.Start -ne 2 -or $registry.DelayedAutoStart -ne 1) {throw 'Delayed startup is not configured'}
Assert-ServiceRecovery
foreach ($database in $Databases) {
    if ($database -notmatch '^\w+$') {throw 'Invalid database name'}
    $path = Join-Path $target ('health\stream-' + $database + '.json')
    $record = Read-HealthRecord $path
    $age = [DateTime]::UtcNow - ([DateTime]$record.CheckedUtc).ToUniversalTime()
    Write-Host "$database $($record.State) id=$($record.Id) offset=$($record.Offset)"
    if ($record.Database -cne $database -or $record.Pid -ne $svc.ProcessId -or
        $age.TotalSeconds -lt -5 -or $age.TotalSeconds -gt 100 -or
        $record.State -notin @('reading','writing','caught-up') -or $record.Offset -le 0) {
        throw "Unconfirmed or stale export for $database"
    }
}
