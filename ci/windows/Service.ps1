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
        Start-Service -Name $service
        (Get-Service -Name $service).WaitForStatus('Running',[timespan]::FromSeconds(45))
    } catch {
        if ((Get-Service -Name $service).Status -ne 'Stopped') {Stop-Service -Name $service}
        & sc.exe delete $service | Out-Null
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
    if ($svc.State -ne 'Stopped') {
        Stop-Service -Name $service
        (Get-Service -Name $service).WaitForStatus('Stopped',[timespan]::FromSeconds(45))
    }
    & sc.exe delete $service | Out-Null
    if ($LASTEXITCODE -ne 0) {throw 'Removal failed'}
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
foreach ($database in $Databases) {
    if ($database -notmatch '^\w+$') {throw 'Invalid database name'}
    $path = Join-Path $target ('health\stream-' + $database + '.json')
    $record = Get-Content -LiteralPath $path -Raw -Encoding UTF8 | ConvertFrom-Json
    $age = [DateTime]::UtcNow - ([DateTime]$record.CheckedUtc).ToUniversalTime()
    Write-Host "$database $($record.State) id=$($record.Id) offset=$($record.Offset)"
    if ($record.Database -cne $database -or $record.Pid -ne $svc.ProcessId -or
        $age.TotalSeconds -lt -5 -or $age.TotalSeconds -gt 100 -or
        $record.State -notin @('reading','writing','caught-up') -or $record.Offset -le 0) {
        throw "Unconfirmed or stale export for $database"
    }
}
