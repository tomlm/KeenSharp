#Requires -Version 7
<#
.SYNOPSIS
    Times binary-trees with hyperfine: the C# variants as NativeAOT against like-for-like Rust programs.

.DESCRIPTION
    Builds the C# variants (the GC baseline, the hand-written Keen# lowerings, and binarytrees.ks compiled by the Keen#
    compiler with each backing) as NativeAOT (win-x64) and the Rust programs (cargo build --release), checks every
    program's output at the chosen depth against expected/n<Depth>.txt (when it exists), then runs hyperfine on two
    groups, each command in its own process with -N (no shell):

      parallel  Rust #5 (bumpalo + rayon, RAYON_NUM_THREADS=Threads), Rust bump_workers (the Keen# lowerings' own
                structure: one arena per worker thread, reset per tree), and the C# variants with --workers Threads.
      single    Rust box_single (a Box per node) and bump_single (one bumpalo arena, reset per tree), and the C#
                variants with --workers 1.

    Rust's fastest entries use arenas and threads; comparing like with like means the parallel group for those and
    the single group for per-node allocation versus arena reset. Run it on a quiet machine: at a few hundred ms per
    run, another busy process can swing results by 30%.

.EXAMPLE
    ./run-hyperfine.ps1                      # depth 21, 10 runs, 2 warm-ups, 4 threads
    ./run-hyperfine.ps1 -WorkstationGC       # .NET variants with DOTNET_gcServer=0
#>
[CmdletBinding()]
param(
    [ValidateRange(4, 30)] [int] $Depth = 21,
    [ValidateRange(2, 1000)] [int] $Runs = 10,
    [ValidateRange(0, 100)] [int] $Warmup = 2,
    [ValidateRange(1, 1024)] [int] $Threads = 4,
    [ValidateSet('parallel', 'single')] [string[]] $Groups = @('parallel', 'single'),
    [switch] $WorkstationGC,
    [switch] $SkipBuild,
    [string] $OutDir = (Join-Path $PSScriptRoot 'results')
)

$ErrorActionPreference = 'Stop'
$rid = 'win-x64'

function Find-Tool([string] $name, [string[]] $candidates) {
    $found = (Get-Command $name -ErrorAction SilentlyContinue).Source
    if ($found) { return $found }
    foreach ($candidate in $candidates) { if ($candidate -and (Test-Path $candidate)) { return $candidate } }
    throw "$name not found."
}

$hyperfine = Find-Tool 'hyperfine' @("$env:LOCALAPPDATA\Microsoft\WinGet\Links\hyperfine.exe")
$cargo = Find-Tool 'cargo' @("$env:USERPROFILE\.cargo\bin\cargo.exe")
$cargoDir = Split-Path $cargo
if ($env:PATH -notlike "*$cargoDir*") { $env:PATH = "$cargoDir;$env:PATH" }

$csharp = @('CSharpGC', 'PooledGC', 'NoGC', 'Keen', 'KeenNative')
$exe = @{}
foreach ($v in $csharp) {
    $exe[$v] = Join-Path $PSScriptRoot "BinaryTrees.$v/bin/Release/net10.0/$rid/publish/BinaryTrees.$v.exe"
}
$rustDir = Join-Path $PSScriptRoot 'rust'
foreach ($r in @('binarytrees', 'bump_workers', 'box_single', 'bump_single')) {
    $exe[$r] = Join-Path $rustDir "target/release/$r.exe"
}

if (-not $SkipBuild) {
    # NativeAOT links with the Visual Studio C++ tools; their vcvarsall.bat expects vswhere.exe on PATH.
    $installer = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer'
    if ((Test-Path $installer) -and $env:PATH -notlike "*$installer*") { $env:PATH = "$installer;$env:PATH" }
    foreach ($v in $csharp) {
        Write-Host "Publishing BinaryTrees.$v (NativeAOT, $rid)..."
        dotnet publish (Join-Path $PSScriptRoot "BinaryTrees.$v/BinaryTrees.$v.csproj") -c Release -r $rid --nologo -v:q | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish BinaryTrees.$v failed." }
    }
    Write-Host 'Building Rust (cargo build --release)...'
    & $cargo build --release --manifest-path (Join-Path $rustDir 'Cargo.toml') | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'cargo build failed.' }
}

if ($WorkstationGC) { $env:DOTNET_gcServer = '0' } else { Remove-Item Env:DOTNET_gcServer -ErrorAction SilentlyContinue }

# Check every program's output once before timing it.
$expected = Join-Path $PSScriptRoot "expected/n$Depth.txt"
$env:RAYON_NUM_THREADS = [string]$Threads
foreach ($name in $exe.Keys) {
    # @(...) keeps a one-element result an array; a bare string would be splatted character by character.
    $runArgs = @(if ($csharp -contains $name) { "$Depth", "--workers", "$Threads" } else { "$Depth" })
    # Native output arrives as lines; join them without the trailing newline Out-String would add.
    $out = ((& $exe[$name] @runArgs) -join "`n")
    if ($LASTEXITCODE -ne 0) { throw "$name exited with $LASTEXITCODE." }
    if (Test-Path $expected) {
        $want = [IO.File]::ReadAllText($expected)
        $want = $want.Replace("`r`n", "`n").TrimEnd("`n")
        if ($out -cne $want) {
            $i = 0
            while ($i -lt [Math]::Min($out.Length, $want.Length) -and $out[$i] -eq $want[$i]) { $i++ }
            throw "$name printed the wrong output at depth $Depth (lengths $($out.Length)/$($want.Length), first difference at $i)."
        }
        Write-Host "  output ok: $name"
    }
}

New-Item -ItemType Directory -Force $OutDir | Out-Null
$gcLabel = if ($WorkstationGC) { 'workstation GC' } else { 'server GC' }
foreach ($group in $Groups) {
    if ($group -eq 'parallel') {
        $env:RAYON_NUM_THREADS = [string]$Threads
        $commands = @(
            @{ Name = "Rust #5 (bumpalo + rayon, $Threads threads)"; Cmd = "`"$($exe['binarytrees'])`" $Depth" }
            @{ Name = "Rust bumpalo, $Threads workers, reset per tree"; Cmd = "`"$($exe['bump_workers'])`" $Depth" }
            @{ Name = "C# GC (NativeAOT, $Threads workers, $gcLabel)"; Cmd = "`"$($exe['CSharpGC'])`" $Depth --workers $Threads" }
            @{ Name = "Keen# PooledGC lowering (NativeAOT, $Threads workers)"; Cmd = "`"$($exe['PooledGC'])`" $Depth --workers $Threads" }
            @{ Name = "Keen# NoGC lowering (NativeAOT, $Threads workers)"; Cmd = "`"$($exe['NoGC'])`" $Depth --workers $Threads" }
            @{ Name = "Keen# compiled, Arena (NativeAOT, $Threads workers)"; Cmd = "`"$($exe['Keen'])`" $Depth --workers $Threads" }
            @{ Name = "Keen# compiled, NativeArena (NativeAOT, $Threads workers)"; Cmd = "`"$($exe['KeenNative'])`" $Depth --workers $Threads" }
        )
    }
    else {
        $env:RAYON_NUM_THREADS = '1'
        $commands = @(
            @{ Name = 'Rust Box per node (1 thread)'; Cmd = "`"$($exe['box_single'])`" $Depth" }
            @{ Name = 'Rust bumpalo, reset per tree (1 thread)'; Cmd = "`"$($exe['bump_single'])`" $Depth" }
            @{ Name = "C# GC (NativeAOT, 1 worker, $gcLabel)"; Cmd = "`"$($exe['CSharpGC'])`" $Depth --workers 1" }
            @{ Name = 'Keen# PooledGC lowering (NativeAOT, 1 worker)'; Cmd = "`"$($exe['PooledGC'])`" $Depth --workers 1" }
            @{ Name = 'Keen# NoGC lowering (NativeAOT, 1 worker)'; Cmd = "`"$($exe['NoGC'])`" $Depth --workers 1" }
            @{ Name = 'Keen# compiled, Arena (NativeAOT, 1 worker)'; Cmd = "`"$($exe['Keen'])`" $Depth --workers 1" }
            @{ Name = 'Keen# compiled, NativeArena (NativeAOT, 1 worker)'; Cmd = "`"$($exe['KeenNative'])`" $Depth --workers 1" }
        )
    }

    $hfArgs = @('-N', '--warmup', "$Warmup", '--runs', "$Runs", '--style', 'basic',
        '--export-markdown', (Join-Path $OutDir "$group-n$Depth.md"),
        '--export-json', (Join-Path $OutDir "$group-n$Depth.json"))
    foreach ($c in $commands) { $hfArgs += @('-n', $c.Name, $c.Cmd) }
    Write-Host "`n== $group (depth $Depth, $Runs runs, $Warmup warm-ups) =="
    & $hyperfine @hfArgs
    if ($LASTEXITCODE -ne 0) { throw "hyperfine failed for the $group group." }
}

Write-Host "`nResults: $OutDir"
