$ErrorActionPreference = 'Stop'
$compiler = @('Framework64', 'Framework') |
    ForEach-Object { Join-Path $env:WINDIR "Microsoft.NET\$_\v4.0.30319\csc.exe" } |
    Where-Object { Test-Path -LiteralPath $_ } |
    Select-Object -First 1
if (-not $compiler) { throw 'Install .NET Framework 4.8 to run the STL tests.' }

$geometry = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Geometry.cs'
$plate = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Plate.cs'
$porosity = @(Get-ChildItem -Path (Join-Path (Split-Path -Parent $PSScriptRoot) 'src\Porosity*.cs') | ForEach-Object { $_.FullName })
$example = Join-Path (Split-Path -Parent $PSScriptRoot) 'examples\chamfered-plate.stl'
$srcRoot = Join-Path (Split-Path -Parent $PSScriptRoot) 'src'
$comparisonFiles = @(Get-ChildItem -LiteralPath $srcRoot -Filter 'FamilyComparison*.cs' | ForEach-Object { $_.FullName })
$comparisonTest = Join-Path $PSScriptRoot 'FamilyComparisonRegression.cs'
$refinementFiles = @(Get-ChildItem -LiteralPath $srcRoot -Filter 'LocalRefinement*.cs' | ForEach-Object { $_.FullName })
$refinementTest = Join-Path $PSScriptRoot 'LocalRefinementRegression.cs'
$solidFiles = @(Get-ChildItem -LiteralPath $srcRoot -Filter 'Solid*.cs' | ForEach-Object { $_.FullName })
$gradedFiles = @(Get-ChildItem -LiteralPath $srcRoot -Filter 'Graded*.cs' | ForEach-Object { $_.FullName })
$morphFiles = @(Get-ChildItem -LiteralPath $srcRoot -Filter 'Morph*.cs' | ForEach-Object { $_.FullName })
$poreFiles = @(Get-ChildItem -LiteralPath $srcRoot -Filter 'Pore*.cs' | ForEach-Object { $_.FullName })
$routeTest = Join-Path $PSScriptRoot 'PoreRouteRegression.cs'
$depthFiles = @(Get-ChildItem -LiteralPath $srcRoot -Filter 'Depth*.cs' | ForEach-Object { $_.FullName })
$projectFile = Join-Path $srcRoot 'ProjectFile.cs'
$catalog = @((Join-Path $srcRoot 'Catalog.cs'), (Join-Path $srcRoot 'StructureAdvisor.cs'))
$catalogTest = Join-Path $PSScriptRoot 'CatalogRegression.cs'
$projectTest = Join-Path $PSScriptRoot 'ProjectRegression.cs'
$solidTest = Join-Path $PSScriptRoot 'SolidRegression.cs'
$intersectionTest = Join-Path $PSScriptRoot 'SolidIntersectionRegression.cs'
$test = Join-Path $PSScriptRoot 'StlRegression.cs'
$plateTest = Join-Path $PSScriptRoot 'PlateRegression.cs'
$porosityTest = Join-Path $PSScriptRoot 'PorosityRegression.cs'
$surfaceTest = Join-Path $PSScriptRoot 'SurfaceRegression.cs'
$gradedTest = Join-Path $PSScriptRoot 'GradedRegression.cs'
$morphTest = Join-Path $PSScriptRoot 'MorphRegression.cs'
$clearanceTest = Join-Path $PSScriptRoot 'MorphClearanceRegression.cs'
$bridgeTest = Join-Path $PSScriptRoot 'MorphBandBridgeRegression.cs'
$depthTest = Join-Path $PSScriptRoot 'DepthRegression.cs'
$largeStlTest = Join-Path $PSScriptRoot 'LargeStlRegression.cs'
$containmentTest = Join-Path $PSScriptRoot 'StlContainmentRegression.cs'
$poreTest = Join-Path $PSScriptRoot 'StlPorePaths.cs'
$scratch = Join-Path $PSScriptRoot ('.run-' + [guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $scratch)
$exe = Join-Path $scratch 'StlRegression.exe'
$stl = Join-Path $scratch 'sample.stl'
try {
    & $compiler /nologo /target:exe /optimize+ /codepage:65001 /langversion:5 "/out:$exe" /r:System.Runtime.Serialization.dll $geometry $plate $porosity $solidFiles $refinementFiles $gradedFiles $morphFiles $poreFiles $depthFiles $projectFile $catalog $comparisonFiles $test $plateTest $porosityTest $surfaceTest $gradedTest $morphTest $clearanceTest $bridgeTest $routeTest $refinementTest $depthTest $largeStlTest $containmentTest $poreTest $solidTest $intersectionTest $projectTest $catalogTest $comparisonTest
    if ($LASTEXITCODE -ne 0) { throw 'Compilation failed.' }
    & $exe $stl $example
    if ($LASTEXITCODE -ne 0) { throw 'STL regression failed.' }
} finally {
    foreach ($file in @($exe, $stl)) {
        if (Test-Path -LiteralPath $file) { Remove-Item -LiteralPath $file -Force }
    }
    [IO.Directory]::Delete($scratch)
}
