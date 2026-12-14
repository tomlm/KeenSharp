<#
.SYNOPSIS
    Runs the CellBuffer footprint harness for each implementation, under the JIT and as NativeAOT, and tabulates it.

.DESCRIPTION
    Builds the harness (Release) for the JIT and publishes it once as NativeAOT, then runs every implementation
    -Runs times per mode, each run in its own process so process-wide numbers (peak working set, private bytes,
    GC counts) belong to one implementation. Prints the median of each column per mode and implementation, and
    optionally saves every raw CSV line.

.EXAMPLE
    ./run-footprint.ps1 -Runs 5 -Seconds 10 -OutCsv footprint.csv

.EXAMPLE
    ./run-footprint.ps1 -Runs 1 -Seconds 2 -Modes jit    # quick smoke test, no AOT publish
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 1000)] [int] $Runs = 3,
    [double] $Seconds = 10,
    [string[]] $Implementations = @('baseline', 'nogc', 'pooled', 'nativepooled'),
    [ValidateSet('jit', 'aot')] [string[]] $Modes = @('jit', 'aot'),
    [string] $RuntimeIdentifier = 'win-x64',
    [string] $OutCsv
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'CellBuffer.Footprint.csproj'
$exeName = if ($IsWindows -or $env:OS -eq 'Windows_NT') { 'CellBuffer.Footprint.exe' } else { 'CellBuffer.Footprint' }
$executables = @{}

if ($Modes -contains 'jit') {
    Write-Host 'Building for the JIT (Release)...'
    dotnet build $project -c Release --nologo -v:q | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed.' }
    $executables['jit'] = Join-Path $PSScriptRoot "bin/Release/net10.0/$exeName"
}

if ($Modes -contains 'aot') {
    # NativeAOT links with the Visual Studio C++ tools; their vcvarsall.bat expects vswhere.exe on PATH.
    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    if (${env:ProgramFiles(x86)} -and (Test-Path (Join-Path $installer 'vswhere.exe')) -and ($env:PATH -notlike "*$installer*")) {
        $env:PATH = "$installer;$env:PATH"
    }

    Write-Host "Publishing NativeAOT ($RuntimeIdentifier)..."
    dotnet publish $project -c Release -r $RuntimeIdentifier --nologo -v:q | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish (NativeAOT) failed; see the output above.' }
    $executables['aot'] = Join-Path $PSScriptRoot "bin/Release/net10.0/$RuntimeIdentifier/publish/$exeName"
}

$header = (& $executables[$Modes[0]] --header-only).Trim()
$lines = [System.Collections.Generic.List[string]]::new()
foreach ($mode in $Modes) {
    foreach ($impl in $Implementations) {
        for ($run = 1; $run -le $Runs; $run++) {
            Write-Host "  $mode $impl run $run/$Runs"
            $line = (& $executables[$mode] $impl --seconds $Seconds.ToString([System.Globalization.CultureInfo]::InvariantCulture)).Trim()
            if ($LASTEXITCODE -ne 0) { throw "$mode $impl exited with $LASTEXITCODE." }
            $lines.Add($line)
        }
    }
}

if ($OutCsv) {
    Set-Content -Path $OutCsv -Value (@($header) + $lines)
    Write-Host "Raw results: $OutCsv"
}

function Get-Median([double[]] $values) {
    $sorted = $values | Sort-Object
    $n = $sorted.Count
    if ($n % 2) { return $sorted[($n - 1) / 2] }
    return ($sorted[$n / 2 - 1] + $sorted[$n / 2]) / 2
}

$rows = $lines | ConvertFrom-Csv -Header ($header -split ',')
$rows | Group-Object mode, impl | Sort-Object { $Modes.IndexOf($_.Group[0].mode) }, { $Implementations.IndexOf($_.Group[0].impl) } | ForEach-Object {
    $g = $_.Group
    [pscustomobject]@{
        Mode            = $g[0].mode
        Impl            = $g[0].impl
        Runs            = $g.Count
        'Steps/s'       = [math]::Round((Get-Median ($g | ForEach-Object { [double]$_.steps_per_s })), 1)
        'Workload GC B' = [long] (Get-Median ($g | ForEach-Object { [double]$_.gc_alloc_workload_bytes }))
        'Total GC MB'   = [math]::Round((Get-Median ($g | ForEach-Object { [double]$_.gc_alloc_total_bytes })) / 1MB, 2)
        Gen0            = [long] (Get-Median ($g | ForEach-Object { [double]$_.gen0 }))
        Gen1            = [long] (Get-Median ($g | ForEach-Object { [double]$_.gen1 }))
        Gen2            = [long] (Get-Median ($g | ForEach-Object { [double]$_.gen2 }))
        'Peak WS MB'    = [math]::Round((Get-Median ($g | ForEach-Object { [double]$_.peak_working_set_bytes })) / 1MB, 1)
        'Private MB'    = [math]::Round((Get-Median ($g | ForEach-Object { [double]$_.private_bytes })) / 1MB, 1)
    }
} | Format-Table -Property * -AutoSize | Out-String -Width 250 | Write-Host
