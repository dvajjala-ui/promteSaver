# Compiles and runs the TypingRecorder self-tests against ..\src with the in-box
# .NET Framework C# compiler (same toolchain/reference set as build.ps1). No SDK,
# NuGet, or project file required.
#
#   LogicTest - headless logic self-tests (crypto, Markdown seam + data-loss,
#               recall, proofreading, redaction, backup import, Append<->Parse
#               round-trip, process-name resolution). Pure logic; no window.
#   FormTest  - constructs every dialog + the Library panel offscreen. Needs an
#               interactive desktop session (WinForms Show); skip with -NoForms
#               on a headless/CI box.
#
# Both compile the whole of ..\src plus one test file, overriding the entry point
# with /main, so they exercise the real production code (internal members are
# visible because they compile into the same assembly). build.ps1 only globs
# src\*.cs, so these test files never end up in the shipped exe.
#
# The logic tests write ONLY throwaway dated day files (1997/1998/1999) under
# Documents\TypingRecorder and delete them again; they skip bulk
# conversion/retention if real captures are present.
[CmdletBinding()]
param([switch]$NoForms)
$ErrorActionPreference = 'Stop'

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $csc)) { throw 'The .NET Framework C# compiler (csc.exe) was not found.' }

$uia = Join-Path (Split-Path $csc -Parent) 'WPF'
$uiaTypes  = Join-Path $uia 'UIAutomationTypes.dll'
$uiaClient = Join-Path $uia 'UIAutomationClient.dll'

$root    = Split-Path $PSScriptRoot -Parent
$src     = Join-Path $root 'src'
$outDir  = Join-Path $env:TEMP 'tr_tests_out'
New-Item -ItemType Directory -Force -Path $outDir | Out-Null

$srcFiles = Get-ChildItem -LiteralPath $src -Filter *.cs | ForEach-Object { $_.FullName }
$refs = @(
    '/reference:System.dll',
    '/reference:System.Core.dll',
    '/reference:System.Drawing.dll',
    '/reference:System.Windows.Forms.dll',
    '/reference:System.Security.dll',
    '/reference:System.IO.Compression.dll',
    '/reference:System.IO.Compression.FileSystem.dll',
    '/reference:System.Net.Http.dll',
    ('/reference:' + $uiaTypes),
    ('/reference:' + $uiaClient)
)

function Build-And-Run([string]$name, [string]$mainClass, [string]$target, [string]$testFile) {
    $exe = Join-Path $outDir ($name + '.exe')
    Write-Host ("--- building " + $name + " ---")
    # Pipe tool/exe output to Out-Host so it shows on the console but does NOT leak
    # into this function's return value (PowerShell collects uncaptured output).
    & $csc /nologo ('/target:' + $target) /platform:anycpu /warn:4 ('/main:TypingRecorder.' + $mainClass) `
        ('/out:' + $exe) @refs @srcFiles $testFile | Out-Host
    if ($LASTEXITCODE -ne 0) { throw ($name + ' failed to compile.') }
    Write-Host ("--- running " + $name + " ---")
    & $exe | Out-Host
    return $LASTEXITCODE
}

$logicCode = Build-And-Run 'LogicTest' 'LogicTest' 'exe' (Join-Path $PSScriptRoot 'LogicTest.cs')
Write-Host ''

$formCode = 0
if ($NoForms) {
    Write-Host 'Skipping FormTest (-NoForms).'
} else {
    $formCode = Build-And-Run 'FormTest' 'FormTest' 'exe' (Join-Path $PSScriptRoot 'FormTest.cs')
}

Write-Host ''
Write-Host ('LogicTest: ' + $(if ($logicCode -eq 0) { 'PASS' } else { 'FAIL' }))
if (-not $NoForms) { Write-Host ('FormTest : ' + $(if ($formCode -eq 0) { 'PASS' } else { 'FAIL' })) }

$overall = $logicCode + $formCode
if ($overall -ne 0) { Write-Host ''; Write-Host 'TESTS FAILED'; exit 1 }
Write-Host ''; Write-Host 'ALL TESTS PASSED'; exit 0
