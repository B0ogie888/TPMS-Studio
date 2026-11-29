param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'dist'),
    [string]$ExpectedTag,
    [switch]$StudioOnly,
    [string]$CuraBundle = (Join-Path $PSScriptRoot 'dist\cura-wall-direction\TPMS-Cura-5.11.zip'),
    [string]$CuraSourceArchive,
    [string]$SleeveDirectory
)
$ErrorActionPreference = 'Stop'

if (!$StudioOnly) {
    $CuraBundle = (Resolve-Path -LiteralPath $CuraBundle).Path
    if (!$CuraSourceArchive) { $CuraSourceArchive = Join-Path (Split-Path -Parent $CuraBundle) 'TPMS-Cura-5.11-source.zip' }
    $CuraSourceArchive = (Resolve-Path -LiteralPath $CuraSourceArchive).Path
    $curaSourceHash = '8d7b9976b574f0b12daae9081a7890adacd059a9acac61e1caab90194dbec4d6'
    if ((Get-FileHash -LiteralPath $CuraSourceArchive).Hash -ne $curaSourceHash) {
        throw 'The supplied Cura source archive does not match the 5.11.0-tpms.1 release.'
    }
}

& (Join-Path $PSScriptRoot 'tests\run.ps1')
$packageBuild = Join-Path $PSScriptRoot 'bin\package'
& (Join-Path $PSScriptRoot 'build.ps1') -OutputDirectory $packageBuild
$executable = Join-Path $packageBuild 'TPMS-Studio.exe'
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo($executable).ProductVersion
$prefix = "TPMS-Studio-$version"
if ($ExpectedTag -and $ExpectedTag -cne "v$version") { throw "Tag $ExpectedTag does not match application version v$version." }
if ($StudioOnly) { $prefix += '-editor' }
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

function Add-CuraFiles([string]$root, [hashtable]$shared, [hashtable]$runtime) {
    # Pin the tested launcher, DLLs and their notices independently of the outer ZIP.
    # This accepts both the build input and the published all-in-one Windows archive.
    $files = @((Get-Item -LiteralPath (Join-Path $root 'Cura-TPMS.exe')))
    foreach ($directory in 'engine','licenses') {
        $files += @(Get-ChildItem -File -Recurse -LiteralPath (Join-Path $root $directory))
    }
    [string[]]$checks = foreach ($file in $files) {
        $entry = $file.FullName.Substring($root.Length + 1).Replace('\','/')
        if ($entry.StartsWith('licenses/')) { $shared[$entry] = $file.FullName }
        $runtime[$entry] = $file.FullName
        '{0}  {1}' -f (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant(), $entry
    }
    [Array]::Sort($checks, [StringComparer]::Ordinal)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes(($checks -join "`n") + "`n")
        $hash = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-','')
    } finally { $sha.Dispose() }
    if ($hash -ne '1a43ab72e30d820286e51011aee011f2ab10da8f277ffffd57a8339a163be982') {
        throw 'Cura runtime files or third-party notices differ from the verified 5.11.0-tpms.1 build.'
    }
}

$shared = @{}
foreach ($file in @('README.md','preview.png','LICENSE')) { $shared[$file] = Join-Path $PSScriptRoot $file }
foreach ($directory in @('docs','examples')) {
    foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $directory) -File)) {
        $shared["$directory/$($file.Name)"] = $file.FullName
    }
}
$guide = 'tools/cura-wall-direction/README.md'
$shared[$guide] = Join-Path $PSScriptRoot $guide
$runtime = @{'TPMS-Studio.exe' = $executable}
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('tpms-release-' + [guid]::NewGuid().ToString('N'))
try {
    if (!$StudioOnly) {
        [IO.Compression.ZipFile]::ExtractToDirectory($CuraBundle, $scratch)
        $bundleRoot = $scratch
        if (!(Test-Path -LiteralPath (Join-Path $scratch 'Cura-TPMS.exe'))) {
            $bundleRoot = Join-Path $scratch 'TPMS-Cura-5.11'
        }
        Add-CuraFiles $bundleRoot $shared $runtime
        if (!$SleeveDirectory) {
            $SleeveDirectory = Join-Path $bundleRoot 'examples'
            if (!(Test-Path -LiteralPath $SleeveDirectory)) {
                $SleeveDirectory = Join-Path $PSScriptRoot 'dist\cura-sleeve-verification\after'
            }
        }
        $sleeves = @{
            'I2Y.stl' = '55aade0e2070f62d6f6364730c31aa411b1c44f70ca61f639c93a8389b178a62'
            'SchwarzP.stl' = 'f00b742a56cb12d9c8295b4b88d0fa7aaa43f6566b3743e206692b5b50f7e10c'
        }
        foreach ($name in $sleeves.Keys) {
            $path = Join-Path $SleeveDirectory $name
            if ((Get-FileHash -LiteralPath $path).Hash -ne $sleeves[$name]) { throw "Unexpected control fixture: $name" }
            $shared["examples/$name"] = $path
        }
    }
    foreach ($entry in $shared.Keys) { $runtime[$entry] = $shared[$entry] }
    New-Package "$prefix-windows.zip" $runtime

    $source = $shared.Clone()
    foreach ($file in @('.gitignore','build.ps1','package.ps1','TPMS-Studio.csproj')) {
        $source[$file] = Join-Path $PSScriptRoot $file
    }
    foreach ($directory in @('src','tests','.github/workflows','tools/cura-wall-direction')) {
        foreach ($file in (Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot $directory) -File -Force)) {
            $source["$directory/$($file.Name)"] = $file.FullName
        }
    }
    New-Package "$prefix-source.zip" $source
} finally {
    if ((Test-Path -LiteralPath $scratch) -and
        ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($scratch)) -eq [IO.Path]::GetTempPath().TrimEnd('\'))) {
        Remove-Item -LiteralPath $scratch -Force -Recurse
    }
}

$manifest = Join-Path $target "$prefix-SHA256SUMS.txt"
$archives = @("$prefix-windows.zip","$prefix-source.zip")
if (!$StudioOnly) {
    $sourceName = 'TPMS-Cura-5.11-source.zip'
    $destination = Join-Path $target $sourceName
    if ($CuraSourceArchive -ne $destination) { Copy-Item -LiteralPath $CuraSourceArchive -Destination $destination -Force }
    $archives += $sourceName
}
$checksums = foreach ($name in $archives) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $target $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name"
}
[IO.File]::WriteAllLines($manifest, [string[]]$checksums, [Text.Encoding]::ASCII)
Write-Output $manifest
