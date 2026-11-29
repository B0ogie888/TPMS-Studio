param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist'), [string]$ExpectedTag)
$ErrorActionPreference = 'Stop'

& (Join-Path $PSScriptRoot 'tests\run.ps1')
$packageBuild = Join-Path $PSScriptRoot 'bin\package'
& (Join-Path $PSScriptRoot 'build.ps1') -OutputDirectory $packageBuild
$executable = Join-Path $packageBuild 'TPMS-Studio.exe'
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable).ProductVersion
$prefix = "TPMS-Studio-$version"
if ($ExpectedTag -and $ExpectedTag -cne "v$version") { throw "Tag $ExpectedTag does not match application version v$version." }
$target = [IO.Path]::GetFullPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($target)
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

function New-Package([string]$name, [hashtable]$files) {
    $destination = Join-Path $target $name
    $temporary = Join-Path $target ([guid]::NewGuid().ToString('N') + '.tmp')
    try {
        $zip = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
        try {
            foreach ($entry in ($files.Keys | Sort-Object)) {
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $files[$entry], $entry)
            }
        } finally { $zip.Dispose() }
        Move-Item -LiteralPath $temporary -Destination $destination -Force
        Write-Output $destination
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

$shared = @{}
foreach ($file in @('README.md','preview.png')) { $shared[$file] = Join-Path $PSScriptRoot $file }
$license = Join-Path $PSScriptRoot 'LICENSE'
if ([IO.File]::Exists($license)) { $shared['LICENSE'] = $license }
foreach ($directory in @('docs','examples')) {
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $directory) -File)) {
        $shared["$directory/$($file.Name)"] = $file.FullName
    }
}
$runtime = $shared.Clone()
$runtime['TPMS-Studio.exe'] = $executable
New-Package "$prefix-windows.zip" $runtime

$source = $shared.Clone()
foreach ($file in @('.gitignore','build.ps1','package.ps1','TPMS-Studio.csproj')) {
    $source[$file] = Join-Path $PSScriptRoot $file
}
foreach ($directory in @('src','tests','.github/workflows')) {
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $directory) -File -Force)) {
        $source["$directory/$($file.Name)"] = $file.FullName
    }
}
New-Package "$prefix-source.zip" $source

$manifest = Join-Path $target "$prefix-SHA256SUMS.txt"
$checksums = foreach ($name in "$prefix-windows.zip","$prefix-source.zip") {
    $hash = (Get-FileHash -LiteralPath (Join-Path $target $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name"
}
[IO.File]::WriteAllLines($manifest, [string[]]$checksums, [Text.Encoding]::ASCII)
Write-Output $manifest
