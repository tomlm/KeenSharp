<#
.SYNOPSIS
    Builds and runs the binary-trees variants (C# GC baseline, Keen# PooledGC and NoGC lowerings, binarytrees.ks as
    compiled by the Keen# compiler with each backing, Rust #5) and
    tabulates wall time, CPU time, peak working set and GC counts.

.DESCRIPTION
    Builds the C# variants for the JIT (Release) and publishes them as NativeAOT (win-x64 by default), and
    builds the Rust project if cargo is available (on PATH or in %USERPROFILE%\.cargo\bin; skipped with a message
    otherwise). Then runs every variant -Runs times per mode at -Depth, each run in its own process, and checks each
    run's output against the expected output (computed; equal to expected/n10.txt and expected/n21.txt).

    Measured per run, from outside the process: wall time, user + kernel CPU time, and peak working set
    (GetProcessMemoryInfo on the exited process). The .NET variants also run with --stats and report their GC
    collection counts, total allocated bytes and GC pause time on stderr. The table shows the median of each column.

    Parallelism: -Workers sets the C# variants' --workers (default 4, the published C# program's task count) and
    RAYON_NUM_THREADS for Rust. Use -Workers 0 for one per logical processor.

.EXAMPLE
    ./run-binarytrees.ps1                                  # depth 21, 3 runs, JIT + AOT + Rust

.EXAMPLE
    ./run-binarytrees.ps1 -Depth 16 -Runs 1 -Modes jit     # quick smoke test

.EXAMPLE
    ./run-binarytrees.ps1 -Runs 5 -WorkstationGC -OutCsv bt.csv
#>
[CmdletBinding()]
param(
    [ValidateRange(0, 30)] [int] $Depth = 21,
    [ValidateRange(1, 1000)] [int] $Runs = 3,
    [ValidateSet('csharpgc', 'pooledgc', 'nogc', 'keen', 'keennative', 'rust')] [string[]] $Variants = @('csharpgc', 'pooledgc', 'nogc', 'keen', 'keennative', 'rust'),
    [ValidateSet('jit', 'aot')] [string[]] $Modes = @('jit', 'aot'),
    [ValidateRange(0, 1024)] [int] $Workers = 4,
    [switch] $WorkstationGC,
    [string] $RuntimeIdentifier = 'win-x64',
    [switch] $SkipBuild,
    [string] $OutCsv
)

$ErrorActionPreference = 'Stop'
$isWin = $IsWindows -or $env:OS -eq 'Windows_NT'
$exeSuffix = if ($isWin) { '.exe' } else { '' }
$projects = @{
    csharpgc = 'BinaryTrees.CSharpGC'
    pooledgc = 'BinaryTrees.PooledGC'
    nogc     = 'BinaryTrees.NoGC'
    keen       = 'BinaryTrees.Keen'
    keennative = 'BinaryTrees.KeenNative'
}
$dotnetVariants = @($Variants | Where-Object { $projects.ContainsKey($_) })

# --- Build ------------------------------------------------------------------------------------------------------

$targets = [System.Collections.Generic.List[object]]::new()   # @{ Mode; Variant; Exe; Args; IsDotnet }

if ($dotnetVariants.Count -gt 0 -and $Modes -contains 'jit') {
    foreach ($v in $dotnetVariants) {
        $name = $projects[$v]
        $proj = Join-Path $PSScriptRoot "$name/$name.csproj"
        if (-not $SkipBuild) {
            Write-Host "Building $name for the JIT (Release)..."
            dotnet build $proj -c Release --nologo -v:q | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "dotnet build $name failed." }
        }
        $targets.Add(@{ Mode = 'jit'; Variant = $v; Exe = (Join-Path $PSScriptRoot "$name/bin/Release/net10.0/$name$exeSuffix"); IsDotnet = $true })
    }
}

if ($dotnetVariants.Count -gt 0 -and $Modes -contains 'aot') {
    # NativeAOT links with the Visual Studio C++ tools; their vcvarsall.bat expects vswhere.exe on PATH.
    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    if (${env:ProgramFiles(x86)} -and (Test-Path (Join-Path $installer 'vswhere.exe')) -and ($env:PATH -notlike "*$installer*")) {
        $env:PATH = "$installer;$env:PATH"
    }

    foreach ($v in $dotnetVariants) {
        $name = $projects[$v]
        $proj = Join-Path $PSScriptRoot "$name/$name.csproj"
        if (-not $SkipBuild) {
            Write-Host "Publishing $name as NativeAOT ($RuntimeIdentifier)..."
            dotnet publish $proj -c Release -r $RuntimeIdentifier --nologo -v:q | Out-Host
            if ($LASTEXITCODE -ne 0) { throw "dotnet publish (NativeAOT) $name failed; see the output above." }
        }
        $targets.Add(@{ Mode = 'aot'; Variant = $v; Exe = (Join-Path $PSScriptRoot "$name/bin/Release/net10.0/$RuntimeIdentifier/publish/$name$exeSuffix"); IsDotnet = $true })
    }
}

if ($Variants -contains 'rust') {
    $cargo = (Get-Command cargo -ErrorAction SilentlyContinue).Source
    if (-not $cargo -and $env:USERPROFILE) {
        $candidate = Join-Path $env:USERPROFILE ".cargo\bin\cargo$exeSuffix"
        if (Test-Path $candidate) { $cargo = $candidate }
    }
    if (-not $cargo -and $env:HOME) {
        $candidate = Join-Path $env:HOME ".cargo/bin/cargo$exeSuffix"
        if (Test-Path $candidate) { $cargo = $candidate }
    }

    $rustDir = Join-Path $PSScriptRoot 'rust'
    $rustExe = Join-Path $rustDir "target/release/binarytrees$exeSuffix"
    if ($cargo) {
        if (-not $SkipBuild) {
            Write-Host "Building Rust #5 (cargo build --release) with $cargo..."
            # cargo finds rustc next to itself only if its folder is on PATH.
            $cargoDir = Split-Path $cargo
            if ($env:PATH -notlike "*$cargoDir*") { $env:PATH = "$cargoDir$([IO.Path]::PathSeparator)$env:PATH" }
            & $cargo build --release --manifest-path (Join-Path $rustDir 'Cargo.toml') | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'cargo build failed; see the output above.' }
        }
        $targets.Add(@{ Mode = 'native'; Variant = 'rust'; Exe = $rustExe; IsDotnet = $false })
    }
    elseif (Test-Path $rustExe) {
        Write-Host "cargo not found; running the existing $rustExe without rebuilding."
        $targets.Add(@{ Mode = 'native'; Variant = 'rust'; Exe = $rustExe; IsDotnet = $false })
    }
    else {
        Write-Host 'cargo not found (PATH or ~/.cargo/bin): skipping the Rust variant. Install Rust from https://rustup.rs to include it.'
    }
}

if ($targets.Count -eq 0) { throw 'Nothing to run.' }

# --- Measure ----------------------------------------------------------------------------------------------------

if ($isWin -and -not ('BinaryTreesPsapi' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class BinaryTreesPsapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCounters
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
    }

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);

    // Works on an exited process while its handle is still open.
    public static long PeakWorkingSet(IntPtr process)
    {
        var counters = new ProcessMemoryCounters();
        counters.cb = (uint)Marshal.SizeOf<ProcessMemoryCounters>();
        return GetProcessMemoryInfo(process, ref counters, counters.cb) ? (long)counters.PeakWorkingSetSize.ToUInt64() : -1;
    }
}
'@
}

function Get-ExpectedOutput([int] $n) {
    # A tree of depth d has 2^(d+1) - 1 nodes. Matches expected/n10.txt and expected/n21.txt byte for byte.
    $min = 4
    $max = [math]::Max($min + 2, $n)
    $nodes = { param($d) ([long]1 -shl ($d + 1)) - 1 }
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.Append("stretch tree of depth $($max + 1)`t check: $(& $nodes ($max + 1))`n")
    for ($d = $min; $d -le $max; $d += 2) {
        $it = [long]1 -shl ($max - $d + $min)
        [void]$sb.Append("$it`t trees of depth $d`t check: $($it * (& $nodes $d))`n")
    }
    [void]$sb.Append("long lived tree of depth $max`t check: $(& $nodes $max)`n")
    $sb.ToString()
}

$expected = Get-ExpectedOutput $Depth
$fixture = Join-Path $PSScriptRoot "expected/n$Depth.txt"
if ((Test-Path $fixture) -and ([IO.File]::ReadAllText($fixture) -ne $expected)) {
    throw "$fixture doesn't match the computed output."
}

function Invoke-Variant($target) {
    $psi = [System.Diagnostics.ProcessStartInfo]::new($target.Exe)
    $psi.ArgumentList.Add([string]$Depth)
    if ($target.IsDotnet) {
        $psi.ArgumentList.Add('--workers')
        $psi.ArgumentList.Add([string]$Workers)
        $psi.ArgumentList.Add('--stats')
        if ($WorkstationGC) { $psi.Environment['DOTNET_gcServer'] = '0' }
    }
    elseif ($Workers -gt 0) {
        $psi.Environment['RAYON_NUM_THREADS'] = [string]$Workers
    }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $p = [System.Diagnostics.Process]::Start($psi)
    $outTask = $p.StandardOutput.ReadToEndAsync()
    $errTask = $p.StandardError.ReadToEndAsync()
    $p.WaitForExit()
    $sw.Stop()
    $stdout = $outTask.Result
    $stderr = $errTask.Result

    $cpu = $p.TotalProcessorTime.TotalSeconds
    $peak = if ($isWin) { [BinaryTreesPsapi]::PeakWorkingSet($p.Handle) } else { -1 }
    $exit = $p.ExitCode
    $p.Dispose()
    if ($exit -ne 0) { throw "$($target.Mode) $($target.Variant) exited with $exit. $stderr" }

    $stats = @{}
    $line = ($stderr -split "`r?`n") | Where-Object { $_ -like 'binarytrees-stats *' } | Select-Object -First 1
    if ($line) {
        foreach ($pair in ($line -split ' ' | Select-Object -Skip 1)) {
            $k, $val = $pair -split '=', 2
            $stats[$k] = $val
        }
    }

    [pscustomobject]@{
        mode          = $target.Mode
        variant       = $target.Variant
        depth         = $Depth
        workers       = $Workers
        wall_s        = $sw.Elapsed.TotalSeconds
        cpu_s         = $cpu
        peak_ws_bytes = $peak
        gen0          = $stats['gen0']
        gen1          = $stats['gen1']
        gen2          = $stats['gen2']
        alloc_bytes   = $stats['alloc_bytes']
        gc_pause_ms   = $stats['pause_ms']
        server_gc     = $stats['server_gc']
        output_ok     = ($stdout -ceq $expected)
    }
}

$results = [System.Collections.Generic.List[object]]::new()
foreach ($target in $targets) {
    if (-not (Test-Path $target.Exe)) { throw "Missing $($target.Exe); build first (or drop -SkipBuild)." }
    for ($run = 1; $run -le $Runs; $run++) {
        Write-Host "  $($target.Mode) $($target.Variant) depth $Depth run $run/$Runs"
        $r = Invoke-Variant $target
        if (-not $r.output_ok) { Write-Warning "$($target.Mode) $($target.Variant): output differs from the expected output." }
        $results.Add($r)
    }
}

if ($OutCsv) {
    $results | Export-Csv -Path $OutCsv -NoTypeInformation
    Write-Host "Raw results: $OutCsv"
}

function Get-Median([double[]] $values) {
    $sorted = @($values | Sort-Object)
    $n = $sorted.Count
    if ($n -eq 0) { return $null }
    if ($n % 2) { return $sorted[($n - 1) / 2] }
    return ($sorted[$n / 2 - 1] + $sorted[$n / 2]) / 2
}

function Get-MedianOf($group, [string] $column) {
    $values = @($group | ForEach-Object { $_.$column } | Where-Object { $null -ne $_ -and $_ -ne '' } | ForEach-Object { [double]$_ })
    if ($values.Count -eq 0) { return $null }
    Get-Median $values
}

$modeOrder = @('jit', 'aot', 'native')
$variantOrder = @('csharpgc', 'pooledgc', 'nogc', 'rust')
Write-Host ''
Write-Host "binary-trees, depth $Depth, workers $(if ($Workers -eq 0) { 'all' } else { $Workers }), $(if ($WorkstationGC) { 'workstation' } else { 'server' }) GC for .NET; medians of $Runs run(s)"
$results | Group-Object mode, variant | Sort-Object { $modeOrder.IndexOf($_.Group[0].mode) }, { $variantOrder.IndexOf($_.Group[0].variant) } | ForEach-Object {
    $g = $_.Group
    $alloc = Get-MedianOf $g 'alloc_bytes'
    $peak = Get-MedianOf $g 'peak_ws_bytes'
    [pscustomobject]@{
        Mode          = $g[0].mode
        Variant       = $g[0].variant
        Runs          = $g.Count
        'Wall s'      = [math]::Round((Get-MedianOf $g 'wall_s'), 3)
        'CPU s'       = [math]::Round((Get-MedianOf $g 'cpu_s'), 3)
        'Peak WS MB'  = if ($peak -gt 0) { [math]::Round($peak / 1MB, 1) } else { 'n/a' }
        Gen0          = Get-MedianOf $g 'gen0'
        Gen1          = Get-MedianOf $g 'gen1'
        Gen2          = Get-MedianOf $g 'gen2'
        'Alloc MB'    = if ($null -ne $alloc) { [math]::Round($alloc / 1MB, 1) } else { $null }
        'GC pause ms' = Get-MedianOf $g 'gc_pause_ms'
        'Output'      = if (@($g | Where-Object { -not $_.output_ok }).Count -eq 0) { 'ok' } else { 'MISMATCH' }
    }
} | Format-Table -Property * -AutoSize | Out-String -Width 250 | Write-Host

if (@($results | Where-Object { -not $_.output_ok }).Count -gt 0) {
    throw 'Some runs printed the wrong output; see the warnings above.'
}
