<#
.SYNOPSIS
Opens the two release fixtures from an extracted Windows bundle in Cura Desktop 5.11.0.
.DESCRIPTION
Pass -InstallCura on a fresh Windows runner to install the official MSI. With no
switch the test uses the installed desktop. Both paths launch the bundled
Cura-TPMS.exe and keep the real Desktop, backend and G-code output for each model.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ExtractedDirectory,
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [switch]$InstallCura,
    [string]$CuraDirectory = "$env:ProgramFiles\UltiMaker Cura 5.11.0",
    [string]$Python = 'python'
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $ExtractedDirectory).ProviderPath
$results = [IO.Directory]::CreateDirectory($ResultsDirectory).FullName
$launcher = (Get-Item -LiteralPath (Join-Path $root 'Cura-TPMS.exe')).FullName
$engine = (Get-Item -LiteralPath (Join-Path $root 'engine\CuraEngine.exe')).FullName
$installedExe = Join-Path $CuraDirectory 'UltiMaker-Cura.exe'
$msiName = 'UltiMaker-Cura-5.11.0-win64-X64.msi'
$msiUrl = "https://github.com/Ultimaker/Cura/releases/download/5.11.0/$msiName"
$msiHash = '516c98b40fa49f2da4640b379641ac43e9ae4e72fe363f937b85b14ffe99272f'
if ($InstallCura) {
    if (Test-Path -LiteralPath $installedExe) { throw "Clean install requested but Cura already exists at $installedExe" }
    $installer = Join-Path ([IO.Path]::GetTempPath()) $msiName
    & curl.exe -fL --retry 3 -o $installer $msiUrl
    if ($LASTEXITCODE -ne 0) { throw "Download failed for $msiUrl" }
    if ((Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash -ne $msiHash) {
        throw 'Cura 5.11.0 MSI SHA-256 does not match the official release asset.'
    }
    $installerLog = Join-Path $results 'cura-install.log'
    $install = Start-Process msiexec.exe -ArgumentList "/i `"$installer`" /qn /norestart /L*v `"$installerLog`"" -Wait -PassThru -WindowStyle Hidden
    if ($install.ExitCode -notin @(0, 3010)) { throw "Cura MSI failed with exit code $($install.ExitCode). See $installerLog" }
}
if (-not (Test-Path -LiteralPath $installedExe -PathType Leaf)) { throw "Missing Cura Desktop at $installedExe" }

# Qt ships its software OpenGL implementation with Cura. Use it on hosted VMs
# without a hardware graphics driver, including for the initial OpenGL probe.
$softwareGl = (Get-Item -LiteralPath (Join-Path $CuraDirectory 'PyQt6\Qt6\bin\opengl32sw.dll')).FullName
$priorOpenGl = $env:QT_OPENGL
$priorGlDll = $env:QT_OPENGL_DLL
$priorQuickBackend = $env:QT_QUICK_BACKEND
$fixtures = [ordered]@{
    I2Y = '55aade0e2070f62d6f6364730c31aa411b1c44f70ca61f639c93a8389b178a62'
    SchwarzP = 'f00b742a56cb12d9c8295b4b88d0fa7aaa43f6566b3743e206692b5b50f7e10c'
}
$checks = [ordered]@{}
$engineHash = (Get-FileHash -LiteralPath $engine -Algorithm SHA256).Hash.ToLowerInvariant()
try {
    $env:QT_OPENGL = 'software'
    $env:QT_OPENGL_DLL = $softwareGl
    $env:QT_QUICK_BACKEND = 'software'
    foreach ($name in $fixtures.Keys) {
        $model = (Get-Item -LiteralPath (Join-Path $root "examples\$name.stl")).FullName
        $out = Join-Path $results $name
        if ((Get-FileHash -LiteralPath $model -Algorithm SHA256).Hash -ne $fixtures[$name]) {
            throw "Packaged $name.stl differs from the reference sleeve."
        }
        & $Python (Join-Path $PSScriptRoot 'verify_cura_desktop.py') --launcher $launcher --cura $CuraDirectory --model $model --out $out
        if ($LASTEXITCODE -ne 0) { throw "Cura Desktop check for $name failed. See $out" }
        $record = Get-Content -LiteralPath (Join-Path $out 'desktop.json') -Raw | ConvertFrom-Json
        if ($record.printer -ne 'creality_ender3' -or $record.quality -ne 'standard' -or
            $record.engine_sha256 -ne $engineHash -or $record.model_sha256 -ne $fixtures[$name] -or
            $record.layers -ne 60 -or $record.model_layer_z_mm.Count -ne 60 -or
            $record.minimum_model_moves_per_layer -lt 1 -or $record.diagnostics.Count -ne 0) {
            throw "Unexpected Ender-3, STL, engine or layer result for $name."
        }
        for ($i = 0; $i -lt 60; $i++) {
            if ([Math]::Abs($record.model_layer_z_mm[$i] - ($i + 1) * 0.2) -gt 0.0001) {
                throw "Unexpected deposited Z on layer $i of $name."
            }
        }
        $checks[$name] = $record
    }
} finally {
    $env:QT_OPENGL = $priorOpenGl
    $env:QT_OPENGL_DLL = $priorGlDll
    $env:QT_QUICK_BACKEND = $priorQuickBackend
}
[ordered]@{
    passed = $true
    runner_image = $env:ImageOS
    runner_image_version = $env:ImageVersion
    windows_version = [Environment]::OSVersion.VersionString
    installed_cura_for_test = [bool]$InstallCura
    cura_msi_url = $msiUrl
    release_msi_sha256 = $msiHash
    launcher_sha256 = (Get-FileHash -LiteralPath $launcher -Algorithm SHA256).Hash.ToLowerInvariant()
    engine_sha256 = $engineHash
    models = $checks
} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $results 'released-cura.json') -Encoding UTF8
