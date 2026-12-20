#requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)]
    [ValidateSet('Integrity','Install','Update','Verify','Backup','Rollback')]
    [string]$Mode,
    [string[]]$Databases
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$service = 'EventLogExporter'

function Assert-RegularPath([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) {throw "Unexpected link at $Path"}
}

function Get-DistributionFiles([string]$Root) {
    Assert-RegularPath $Root
    $manifest = Join-Path $Root 'SHA256SUMS.txt'
    Assert-RegularPath $manifest
    $entries = @{}
    foreach ($line in (Get-Content -LiteralPath $manifest -Encoding UTF8)) {
        if ($line -notmatch '^([a-f0-9]{64})  ((?:licenses/)?[a-z0-9][a-z0-9_.-]*)$') {
            throw 'Invalid checksum manifest'
        }
        $name = $Matches[2]
        $hash = $Matches[1]
        if ($entries.ContainsKey($name) -or $name.EndsWith('.') -or
            $name -in @('fork.install','SHA256SUMS.txt','service.json') -or
            ($name -match '^appsettings(\..+)?\.json$' -and $name -ne 'appsettings.example.json')) {
            throw 'Invalid or duplicate distribution entry'
        }
        $entries[$name] = $hash
    }
    foreach ($name in @('Service.ps1','BUILD.json')) {
        if (!$entries.ContainsKey($name)) {throw "Missing manifest entry for $name"}
    }
    return $entries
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
function Test-Distribution([string]$Root, [hashtable]$Entries) {
    Assert-RegularPath (Join-Path $Root 'licenses')
    foreach ($name in $Entries.Keys) {
        $path = Join-Path $Root $name
        $item = Get-Item -LiteralPath $path -Force
        if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            (Get-DistributionSha256 $path) -ne $Entries[$name]) {
            throw "Checksum mismatch for $name"
        }
    }
    Write-Host ('Verified ' + $Entries.Count + ' files')
}
function New-ProtectedDirectory([string]$Path) {
    if (Test-Path -LiteralPath $Path) {throw 'Choose a clean installation or backup location'}
    $null = New-Item -ItemType Directory -Path $Path
    & icacls.exe $Path /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) {throw 'Could not restrict directory permissions'}
}
function Get-SettingsFiles([string]$Root) {
    $settings = @{}
    foreach ($item in (Get-ChildItem -LiteralPath $Root -Force -File -Filter 'appsettings*.json')) {
        if ($item.Name -eq 'appsettings.example.json' -or
            $item.Name -notmatch '^appsettings(\..+)?\.json$') {continue}
        Assert-RegularPath $item.FullName
        $settings[$item.Name] = Get-DistributionSha256 $item.FullName
    }
    if (!$settings.ContainsKey('appsettings.json')) {throw 'Missing installed appsettings.json'}
    return $settings
}

function Assert-Settings([string]$Root, [hashtable]$Expected) {
    $actual = Get-SettingsFiles $Root
    if ($actual.Count -ne $Expected.Count) {throw 'Configuration file list changed'}
    foreach ($name in $Expected.Keys) {
        if ($actual[$name] -ne $Expected[$name]) {throw "Configuration changed for $name"}
    }
}

function Copy-Distribution([string]$Source, [string]$Destination, [hashtable]$Entries,
                           [string]$SettingsRoot, [hashtable]$Settings) {
    New-ProtectedDirectory $Destination
    $null = New-Item -ItemType Directory -Path (Join-Path $Destination 'licenses')
    foreach ($name in (@($Entries.Keys) + @('SHA256SUMS.txt'))) {
        Copy-Item -LiteralPath (Join-Path $Source $name) -Destination (Join-Path $Destination $name)
    }
    foreach ($name in $Settings.Keys) {
        Copy-Item -LiteralPath (Join-Path $SettingsRoot $name) -Destination (Join-Path $Destination $name)
    }
    Assert-Settings $Destination $Settings
    Test-Distribution $Destination $Entries
    if ((Get-DistributionSha256 (Join-Path $Source 'SHA256SUMS.txt')) -ne
        (Get-DistributionSha256 (Join-Path $Destination 'SHA256SUMS.txt'))) {throw 'Manifest copy failed'}
}

function Read-PackageInfo([string]$Root, [hashtable]$Entries) {
    $info = Get-Content -LiteralPath (Join-Path $Root 'BUILD.json') -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($info.application -cnotin @('EventLogExporter','EventLogExportersManager') -or
        $info.repository -cne 'YADeM/OneSTools.EventLog' -or $info.build -notmatch '^[a-f0-9]{40}$' -or
        $info.platform -ne 'win-x64' -or !$Entries.ContainsKey($info.application + '.exe') -or
        !$Entries.ContainsKey($info.application + '.dll')) {throw 'Unsupported application or build'}
    return $info
}

function Get-BackupPath {
    $suffix = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N')
    $folder = Join-Path $env:ProgramFiles ('OneSTools-Backup-' + $suffix)
    return $folder
}

function Save-ServiceInfo([string]$Folder, $ServiceInfo) {
    $ServiceInfo | Select-Object Name,PathName,StartName,StartMode,DelayedAutoStart |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $folder 'service.json') -Encoding UTF8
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

function Assert-LiveConfig([string]$Root) {
    $config = Join-Path $Root 'appsettings.json'
    $raw = Get-Content -LiteralPath $config -Raw -Encoding UTF8
    try { $cfg = $raw | ConvertFrom-Json -ErrorAction Stop } catch { throw 'Expected valid JSON without comments' }
    if ($raw -match 'clickhouse\.example\.invalid' -or $cfg.Exporter.StorageType -ne 1 -or
        $cfg.Exporter.CheckpointMode -notin @('Require','Validate') -or
        $cfg.Exporter.LoadArchive -ne $false -or $cfg.Exporter.HealthFolder -ne 'health') {
        throw 'Use an edited live ClickHouse configuration with health enabled'
    }
}

function Get-ManagedService {
    $info = Get-CimInstance -ClassName Win32_Service -Filter "Name='EventLogExporter'"
    if (!$info -or $info.PathName -ne ('"'+$exe+'"') -or $info.StartName -ne 'LocalSystem') {
        throw 'Expected the original LocalSystem service and executable'
    }
    return $info
}

function Assert-DatabaseList {
    if (!$Databases) {throw 'Specify all expected ClickHouse databases with -Databases'}
    $seen = @{}
    foreach ($name in $Databases) {
        if ($name -notmatch '^\w+$' -or $seen.ContainsKey($name)) {throw 'Invalid or duplicate database name'}
        $seen[$name] = $true
    }
}

function Assert-DelayedStart {
    $registry = Get-ItemProperty -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$service"
    if ($registry.Start -ne 2 -or $registry.DelayedAutoStart -ne 1) {throw 'Delayed startup is not configured'}
}

function Test-Streams([int]$ProcessId, [switch]$Starting) {
    $ready = $true
    foreach ($database in $Databases) {
        $path = Join-Path $target ('health\stream-' + $database + '.json')
        if ($Starting -and !(Test-Path -LiteralPath $path)) {
            $ready = $false
            continue
        }
        $record = Read-HealthRecord $path
        $age = [DateTime]::UtcNow - ([DateTime]$record.CheckedUtc).ToUniversalTime()
        if ($record.Database -cne $database -or $record.Pid -ne $ProcessId -or
            $age.TotalSeconds -lt -5 -or $age.TotalSeconds -gt 100 -or
            $record.State -notin @('reading','writing','caught-up')) {
            throw "Failed or stale export for $database"
        }
        if ($Starting -and ($record.State -eq 'reading' -or $record.Offset -le 0)) {
            $ready = $false
            continue
        }
        if ($record.Offset -le 0) {throw "Unconfirmed export for $database"}
        if (!$Starting) {Write-Host "$database $($record.State) id=$($record.Id) offset=$($record.Offset)"}
    }
    return $ready
}

function Stop-ForUpdate {
    $current = Get-ManagedService
    # Hold the registration and its failure actions. Block any queued restart during the swap.
    Set-Service -Name $service -StartupType Disabled
    $controller = Get-Service -Name $service
    $process = $null
    try {
        if ($controller.Status -ne 'Stopped') {
            $process = Get-Process -Id $current.ProcessId -ErrorAction SilentlyContinue
            if ($process) { $null = $process.Handle }
            if ($controller.Status -ne 'StopPending') { $controller.Stop() }
            $controller.WaitForStatus('Stopped',[timespan]::FromSeconds(45))
            if ($process -and !$process.WaitForExit(15000)) {throw 'Old service process has not exited'}
        }
    } finally {
        if ($process) { $process.Dispose() }
        $controller.Dispose()
    }
}

function Start-AfterUpdate([string]$ExpectedBuild) {
    $null = Get-ManagedService
    if ((Get-Content -LiteralPath $marker -Raw).Trim() -cne $ExpectedBuild) {throw 'Unexpected activation marker'}
    & sc.exe config $service start= delayed-auto | Out-Null
    if ($LASTEXITCODE -ne 0) {throw 'Cannot restore delayed startup'}
    $controller = Get-Service -Name $service
    try {
        if ($controller.Status -eq 'StopPending') {
            $controller.WaitForStatus('Stopped',[timespan]::FromSeconds(45))
        }
        if ($controller.Status -eq 'Stopped') {$controller.Start()}
        $controller.WaitForStatus('Running',[timespan]::FromSeconds(45))
    } finally { $controller.Dispose() }
    Assert-DelayedStart
    $started = Get-ManagedService
    $deadline = [DateTime]::UtcNow.AddSeconds(100)
    do {
        $current = Get-ManagedService
        if ($current.State -ne 'Running' -or $current.ProcessId -ne $started.ProcessId) {
            throw 'Service exited or restarted during validation'
        }
        if (Test-Streams $current.ProcessId -Starting) {
            Write-Host "Confirmed build $ExpectedBuild PID=$($current.ProcessId) for $($Databases -join ',')"
            return
        }
        Start-Sleep -Milliseconds 500
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'Timed out waiting for all exports to write or catch up'
}

function Invoke-PackageUpdate {
    Assert-DatabaseList
    Assert-DelayedStart
    $before = Get-ManagedService
    if ($before.State -ne 'Running') {throw 'Update requires a running service'}
    if ($PSScriptRoot -eq $target -or $PSScriptRoot.StartsWith($target + '\',[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Run Update from a separate unpacked package'
    }
    $previousFiles = Get-DistributionFiles $target
    Test-Distribution $target $previousFiles
    $previous = Read-PackageInfo $target $previousFiles
    Assert-RegularPath $marker
    if ($previous.application -cne $build.application -or
        (Get-Content -LiteralPath $marker -Raw).Trim() -cne $previous.build) {
        throw 'Installed package does not match the service or its marker'
    }
    if ($previous.build -eq $build.build) {throw 'This build is already installed'}
    $null = Test-Streams $before.ProcessId
    foreach ($report in (Get-ChildItem -LiteralPath (Join-Path $target 'health') -File -Filter 'stream-*.json')) {
        $state = Read-HealthRecord $report.FullName
        if ($state.Pid -eq $before.ProcessId -and $state.Database -cnotin $Databases) {
            throw 'Include every active database in -Databases'
        }
    }

    $settings = Get-SettingsFiles $target
    Assert-LiveConfig $target
    $backup = Get-BackupPath
    New-ProtectedDirectory $backup
    Save-ServiceInfo $backup $before
    $restore = Join-Path $backup 'restore'
    $original = Join-Path $backup 'installed'
    $candidate = Join-Path $backup 'candidate'
    # Keep a verified, ready-to-run copy before any service change. Never execute the old installer.
    Copy-Distribution $target $restore $previousFiles $target $settings
    Copy-Item -LiteralPath $marker -Destination $restore
    if ((Get-Content -LiteralPath (Join-Path $restore 'fork.install') -Raw).Trim() -cne $previous.build) {
        throw 'Backup marker mismatch'
    }
    Write-Host "Verified update backup: $backup"
    Copy-Distribution $PSScriptRoot $candidate $files $restore $settings
    Set-Content -LiteralPath (Join-Path $candidate 'fork.install') -Value $build.build -Encoding ASCII

    $current = Get-ManagedService
    if ($current.ProcessId -ne $before.ProcessId -or $current.State -ne 'Running') {
        throw 'Service changed during backup'
    }
    Assert-Settings $target $settings
    $saved = $false
    $activated = $false
    try {
        Stop-ForUpdate
        Assert-Settings $target $settings
        [IO.Directory]::Move($target, $original)
        $saved = $true
        [IO.Directory]::Move($candidate, $target)
        $activated = $true
        Start-AfterUpdate $build.build
        Assert-Settings $target $settings
    } catch {
        $reason = $_.Exception.Message
        Write-Warning "Update failed. Restoring $($previous.build) from $backup"
        try {
            if ($activated) {
                Stop-ForUpdate
                [IO.Directory]::Move($target, (Join-Path $backup 'failed'))
            }
            if ($saved) {[IO.Directory]::Move($restore, $target)}
            Start-AfterUpdate $previous.build
        } catch {
            throw "Update failed ($reason). Rollback needs attention: $($_.Exception.Message). Backup: $backup"
        }
        Write-Host "Previous build restored and verified: $($previous.build)"
        throw "Update failed ($reason). Previous build restored. Backup: $backup"
    }
    # The complete original directory, including logs, now lives in installed.
    # Only the temporary copy we created ourselves can be discarded.
    try {
        Test-Distribution $original $previousFiles
        Assert-Settings $original $settings
        [IO.Directory]::Delete($restore, $true)
    } catch {Write-Warning "Retaining extra recovery copy in $backup"}
    Write-Host "Update succeeded: $($previous.build) -> $($build.build). Backup: $backup"
}

$files = Get-DistributionFiles $PSScriptRoot
Test-Distribution $PSScriptRoot $files
if ($Mode -eq 'Integrity') {return}
if ($env:OS -ne 'Windows_NT' -or ![Environment]::Is64BitProcess) {throw 'Use Windows x64 PowerShell'}
$principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {throw 'Run elevated PowerShell'}
$build = Read-PackageInfo $PSScriptRoot $files
$target = Join-Path $env:ProgramFiles 'OneSTools-EventLogExporter'
$exe = Join-Path $target ($build.application + '.exe')
$marker = Join-Path $target 'fork.install'

$mutex = [Threading.Mutex]::new($false, 'Global\OneSTools.EventLog.Installer')
$locked = $false
try {
    try { $locked = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $locked = $true }
    if (!$locked) {throw 'Another installer operation is in progress'}
    if ($Mode -eq 'Update') {Invoke-PackageUpdate; return}
    $svc = Get-CimInstance -ClassName Win32_Service -Filter "Name='EventLogExporter'"
    if ($Mode -eq 'Install') {
        if ($svc -or (Test-Path -LiteralPath $target) -or
            (Get-Process -Name EventLogExporter,EventLogExportersManager -ErrorAction SilentlyContinue)) {
            throw 'Service, installation directory or another exporter already exists'
        }
        Assert-LiveConfig $PSScriptRoot
        Copy-Distribution $PSScriptRoot $target $files $PSScriptRoot (Get-SettingsFiles $PSScriptRoot)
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
    Test-Distribution $target $files
    if ($Mode -eq 'Backup') {
        $backup = Get-BackupPath
        Copy-Distribution $target $backup $files $target (Get-SettingsFiles $target)
        Copy-Item -LiteralPath $marker -Destination $backup
        Save-ServiceInfo $backup $svc
        Write-Host "Application and configuration backup in $backup. Back up ClickHouse separately."
        return
    }
    Assert-DatabaseList
    if ($svc.State -ne 'Running') {throw 'Expected a running service'}
    Assert-DelayedStart
    Assert-ServiceRecovery
    $null = Test-Streams $svc.ProcessId
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
