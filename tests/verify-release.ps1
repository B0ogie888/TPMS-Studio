param(
    [Parameter(Mandatory=$true)][string]$Manifest,
    [string]$GyroidArtifactsDirectory
)
$ErrorActionPreference = 'Stop'
$manifestPath = (Resolve-Path -LiteralPath $Manifest).Path
$name = [IO.Path]::GetFileName($manifestPath)
if ($name -cnotmatch '^TPMS-Studio-([0-9A-Za-z.-]+)-SHA256SUMS\.txt$') { throw "Unexpected manifest name: $name" }
$version = $Matches[1] -creplace '-editor$',''
$prefix = 'TPMS-Studio-' + $Matches[1]
$archives = @("$prefix-windows.zip", "$prefix-source.zip")
$lines = [IO.File]::ReadAllLines($manifestPath)
$withCura = ($lines.Count -eq 3)
if ($withCura) { $archives += 'TPMS-Cura-5.11-source.zip' }
if ($lines.Count -ne $archives.Count) { throw 'Expected one checksum per archive.' }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')
$scratch = Join-Path $tempRoot ('tpms-package-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($scratch)
try {
    for ($i = 0; $i -lt $archives.Count; $i++) {
        $file = $archives[$i]
        if ($lines[$i] -cnotmatch ('^([a-f0-9]{64})  ' + [regex]::Escape($file) + '$')) { throw "Invalid checksum entry for $file" }
        $expected = $Matches[1]
        $path = Join-Path (Split-Path -Parent $manifestPath) $file
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $expected) { throw "Checksum mismatch: $file" }
        if ($i -lt 2) {
            $folder = @('windows','source')[$i]
            [IO.Compression.ZipFile]::ExtractToDirectory($path, (Join-Path $scratch $folder))
        } else {
            $companion = [IO.Compression.ZipFile]::OpenRead($path)
            try {
                foreach ($entry in 'engine/LICENSE','engine/src/SkeletalTrapezoidation.cpp',
                    'engine/tests/SkeletalTrapezoidationTest.cpp','tools/cura-wall-direction/build-engine.py') {
                    if (!$companion.GetEntry($entry)) { throw "Missing Cura source: $entry" }
                }
            } finally { $companion.Dispose() }
        }
    }
    $runtime = Join-Path $scratch 'windows'
    $source = Join-Path $scratch 'source'
    $exe = Join-Path $runtime 'TPMS-Studio.exe'
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($exe).ProductVersion -cne $version) { throw 'Incorrect packaged application version.' }
    $license = Join-Path $runtime 'LICENSE'
    if (!(Test-Path -LiteralPath $license -PathType Leaf) -or
        [IO.File]::ReadAllText($license) -notmatch '(?m)^MIT License\s*$') {
        throw 'The Windows archive must include the MIT license.'
    }
    foreach ($file in (Get-ChildItem -LiteralPath $runtime -File -Recurse)) {
        if ($file.FullName -eq $exe) { continue }
        $relative = $file.FullName.Substring($runtime.Length + 1)
        if ($withCura -and ($relative -eq 'Cura-TPMS.exe' -or $relative.StartsWith('engine\'))) { continue }
        $copy = Join-Path $source $relative
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) { throw "Archive contents differ: $relative" }
    }
    if ($withCura) {
        foreach ($file in 'Cura-TPMS.exe','engine\CuraEngine.exe','licenses\engine\LICENSE',
            'licenses\COMPONENTS.json','examples\I2Y.stl','examples\SchwarzP.stl') {
            if (![IO.File]::Exists((Join-Path $runtime $file))) { throw "Missing Windows companion file: $file" }
        }
    }
    $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($exe))
    $readProject = $assembly.GetType('TpmsStudio.ProjectFile', $true).GetMethod('Read',[type[]]@([string]))
    $readStl = $assembly.GetType('TpmsStudio.Plate', $true).GetMethod('ReadStl',[type[]]@([string]))
    $examples = Join-Path $runtime 'examples'
    $projects = @(Get-ChildItem -LiteralPath $examples -Filter '*.tpms.json')
    $stls = @(Get-ChildItem -LiteralPath $examples -Filter '*.stl')
    if (!$projects.Count -or !$stls.Count) { throw 'Missing packaged examples.' }
    foreach ($file in $projects) { [void]$readProject.Invoke($null,@($file.FullName)) }
    foreach ($file in $stls) { [void]$readStl.Invoke($null,@($file.FullName)) }
    Write-Output "Opened $($projects.Count) example projects and $($stls.Count) STL files with packaged v$version."
    & (Join-Path $source 'build.ps1') -OutputDirectory (Join-Path $scratch 'rebuild') | Out-Null
    $rebuilt = Join-Path $scratch 'rebuild\TPMS-Studio.exe'
    if ([Diagnostics.FileVersionInfo]::GetVersionInfo($rebuilt).ProductVersion -cne $version) { throw 'Incorrect rebuilt application version.' }
    $wpf = Join-Path $source 'tests\run-morph-diagnostics-wpf.ps1'
    & $wpf -Exe $exe -Onboarding
    & $wpf -Exe $exe -SingleBody
    & $wpf -Exe $exe -GyroidRoundTrip -ArtifactsDirectory $GyroidArtifactsDirectory
    Write-Output "$($archives.Count) archives passed verification: $version"
} finally {
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($scratch)) -eq $tempRoot) {
        Remove-Item -LiteralPath $scratch -Recurse -Force
    }
}
