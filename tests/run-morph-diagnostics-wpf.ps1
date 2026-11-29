param([string]$Exe, [string]$ArtifactsDirectory, [switch]$Clearance, [switch]$LargestFirst, [switch]$BridgeBand,
    [switch]$PoreRoute, [double]$PorePassMm = 0.848, [double]$PoreFailMm = 0.8483, [switch]$LocalRefinement, [switch]$Onboarding, [switch]$Advisor, [switch]$FamilyComparison, [switch]$SingleBody, [switch]$GyroidRoundTrip, [switch]$CuraSleeves)
$ErrorActionPreference = 'Stop'
$modes = @($Clearance,$BridgeBand,$PoreRoute,$LocalRefinement,$Onboarding,$Advisor,$FamilyComparison,$SingleBody,$GyroidRoundTrip,$CuraSleeves)
if (@($modes | Where-Object { $_.IsPresent }).Count -gt 1) { throw 'Select one WPF diagnostic per run.' }
if ($CuraSleeves -and !$ArtifactsDirectory) { throw 'Specify -ArtifactsDirectory for the two Cura STL fixtures.' }
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'examples\iwp-fischer-koch-s-sleeve.tpms.json'
$reference = Join-Path $PSScriptRoot 'morph-diagnostics-sleeve.csv'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('TPMS-morph-WPF-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($scratch)
try {
    $app = Join-Path $scratch 'TPMS-Studio.exe'
    if ($Exe) { Copy-Item -LiteralPath $Exe -Destination $app }
    else { & (Join-Path $root 'build.ps1') -OutputDirectory $scratch | Out-Null }
    $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    if (-not (Test-Path -LiteralPath $framework)) { $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
    $compiler = Join-Path $framework 'csc.exe'
    $qa = Join-Path $scratch 'MorphDiagnosticsWpf.exe'
    $refs = @('System.Xaml.dll','WPF\WindowsBase.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll') |
        ForEach-Object { '/reference:' + (Join-Path $framework $_) }
    $testSources = @((Join-Path $PSScriptRoot 'MorphDiagnosticsWpf.cs'))
    if ($Clearance) { $testSources += '/define:CHECK_CLEARANCE', '/reference:System.Runtime.Serialization.dll', (Join-Path $PSScriptRoot 'MorphClearanceWpf.cs') }
    if ($BridgeBand) { $testSources += '/define:CHECK_BRIDGE_BAND', (Join-Path $PSScriptRoot 'MorphBandBridgeWpf.cs') }
    if ($PoreRoute) { $testSources += '/define:CHECK_PORE_ROUTE', (Join-Path $PSScriptRoot 'PoreRouteWpf.cs') }
    if ($LocalRefinement) { $testSources += '/define:CHECK_REFINEMENT', (Join-Path $PSScriptRoot 'LocalRefinementWpf.cs') }
    if ($Onboarding) { $testSources += '/define:CHECK_ONBOARDING', (Join-Path $PSScriptRoot 'OnboardingWpf.cs') }
    if ($Advisor) { $testSources += '/define:CHECK_ADVISOR', (Join-Path $PSScriptRoot 'StructureAdvisorWpf.cs') }
    if ($FamilyComparison) { $testSources += '/define:CHECK_FAMILY_COMPARISON', (Join-Path $PSScriptRoot 'FamilyComparisonWpf.cs'), (Join-Path $PSScriptRoot 'FamilyPoreComparisonWpf.cs'), (Join-Path $PSScriptRoot 'FamilyBodiesWpf.cs') }
    if ($SingleBody) { $testSources += '/define:CHECK_SINGLE_BODY', '/reference:System.Runtime.Serialization.dll', (Join-Path $PSScriptRoot 'SingleBodyWpf.cs') }
    if ($GyroidRoundTrip) {
        $project = Join-Path $root 'examples\gyroid-28.tpms.json'
        $testSources += '/define:CHECK_GYROID_ROUND_TRIP', '/reference:System.Runtime.Serialization.dll', (Join-Path $PSScriptRoot 'GyroidRoundTripWpf.cs')
    }
    if ($CuraSleeves) {
        $project = Join-Path $root 'examples\i2-y-single-body-sleeve.tpms.json'
        $testSources += '/define:CHECK_CURA_SLEEVES', '/reference:System.Runtime.Serialization.dll', (Join-Path $PSScriptRoot 'CuraSleevesWpf.cs')
    }
    & $compiler /nologo /optimize+ /langversion:5 /codepage:65001 "/out:$qa" "/reference:$app" $refs $testSources
    if ($LASTEXITCODE -ne 0) { throw 'Could not compile the WPF regression.' }
    if ($Clearance) {
        # The standalone project embeds the whole STL. Neither the application nor
        # the project in this directory has a neighbouring reference route to load.
        $isolatedProject = Join-Path $scratch 'control-sleeve.tpms.json'
        Copy-Item -LiteralPath $project -Destination $isolatedProject
        $project = $isolatedProject
    }
    $runArgs = @($project,$reference,$scratch)
    if ($ArtifactsDirectory) {
        $output = [IO.Path]::GetFullPath($ArtifactsDirectory)
        [void][IO.Directory]::CreateDirectory($output)
        $runArgs += $output
    }
    if ($LargestFirst) {
        if (-not $Clearance) { throw '-LargestFirst requires -Clearance' }
        $runArgs += '--largest-first'
    }
    if ($PoreRoute) {
        if (-not $ArtifactsDirectory) { $runArgs += '--no-artifacts' }
        $runArgs += $PorePassMm.ToString('R',[Globalization.CultureInfo]::InvariantCulture)
        $runArgs += $PoreFailMm.ToString('R',[Globalization.CultureInfo]::InvariantCulture)
    }
    & $qa @runArgs
    if ($LASTEXITCODE -ne 0) { throw 'Morph diagnostics WPF regression failed.' }
} finally {
    foreach ($name in 'MorphDiagnosticsWpf.exe','TPMS-Studio.exe','before.stl','selected.stl','all.stl','control-sleeve.tpms.json','bridged.tpms.json','bridged.stl','reopened.stl','pore-bridged.stl','local-sleeve.stl','local-sleeve.tpms.json') {
        $file = Join-Path $scratch $name
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
    }
    foreach ($name in 'Gyroid28.stl','Gyroid28-inner-Gyroid.stl','Gyroid28-inner.tpms.json') {
        $file = Join-Path $scratch $name
        if ([IO.File]::Exists($file)) { [IO.File]::Delete($file) }
    }
    [IO.Directory]::Delete($scratch)
}
