param([string]$OutputDirectory = (Join-Path $PSScriptRoot 'bin'))
$ErrorActionPreference = 'Stop'
$framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path -LiteralPath $framework)) { $framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319' }
$compiler = Join-Path $framework 'csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) { throw 'Install Microsoft .NET Framework 4.8 to build TPMS Studio.' }
$target = [IO.Path]::GetFullPath($OutputDirectory)
[void][IO.Directory]::CreateDirectory($target)
$references = @('System.dll','System.Core.dll','System.Xaml.dll','System.Xml.dll','System.Runtime.Serialization.dll',
    'WPF\WindowsBase.dll','WPF\PresentationCore.dll','WPF\PresentationFramework.dll')
$compileArgs = @('/nologo','/target:winexe','/optimize+','/platform:anycpu','/codepage:65001','/langversion:5',
    ('/out:' + (Join-Path $target 'TPMS-Studio.exe')),
    ('/win32icon:' + (Join-Path $PSScriptRoot 'src\Studio.ico')),
    ('/resource:' + (Join-Path $PSScriptRoot 'src\MainWindow.xaml') + ',TpmsStudio.MainWindow.xaml'))
foreach ($reference in $references) { $compileArgs += '/reference:' + (Join-Path $framework $reference) }
$compileArgs += @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'src') -Filter '*.cs' | ForEach-Object { $_.FullName })
& $compiler @compileArgs
if ($LASTEXITCODE -ne 0) { throw "Compiler exited with code $LASTEXITCODE" }
Write-Output (Join-Path $target 'TPMS-Studio.exe')
