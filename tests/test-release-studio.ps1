param(
    [Parameter(Mandatory = $true)][string]$ExtractedDirectory,
    [Parameter(Mandatory = $true)][string]$ResultsDirectory,
    [string]$ExpectedVersion = '0.1.1'
)

$ErrorActionPreference = 'Stop'
$runtime = (Resolve-Path -LiteralPath $ExtractedDirectory).ProviderPath
$resultsPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ResultsDirectory)
$results = [IO.Directory]::CreateDirectory($resultsPath)
$report = [ordered]@{
    passed = $false
    os = [Environment]::OSVersion.VersionString
    runner_image = $env:ImageOS
    runner_image_version = $env:ImageVersion
    expected_version = $ExpectedVersion
    sleeves_sha256 = [ordered]@{}
}
$process = $null

try {
    $exe = (Get-Item -LiteralPath (Join-Path $runtime 'TPMS-Studio.exe')).FullName
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    $report.product_version = $info.ProductVersion
    $report.file_version = $info.FileVersion
    $report.exe_sha256 = (Get-FileHash -LiteralPath $exe).Hash.ToLowerInvariant()
    if ($info.ProductName -cne 'TPMS Studio' -or $info.ProductVersion -cne $ExpectedVersion) {
        throw "Unexpected executable metadata: $($info.ProductName), $($info.ProductVersion)."
    }

    $fixtures = [ordered]@{
        'I2Y.stl' = '55aade0e2070f62d6f6364730c31aa411b1c44f70ca61f639c93a8389b178a62'
        'SchwarzP.stl' = 'f00b742a56cb12d9c8295b4b88d0fa7aaa43f6566b3743e206692b5b50f7e10c'
    }
    foreach ($name in $fixtures.Keys) {
        $file = Join-Path (Join-Path $runtime 'examples') $name
        $hash = (Get-FileHash -LiteralPath $file).Hash.ToLowerInvariant()
        $report.sleeves_sha256[$name] = $hash
        if ($hash -cne $fixtures[$name]) { throw "Unexpected packaged sleeve: $name" }
    }

    if (-not ('TpmsRelease.WindowProbe' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TpmsRelease
{
    public static class WindowProbe
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr window, StringBuilder value, int size);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam,
            IntPtr lParam, uint flags, uint timeout, out UIntPtr result);

        public static string ClassName(IntPtr window)
        {
            var value = new StringBuilder(256);
            GetClassName(window, value, value.Capacity);
            return value.ToString();
        }

        public static bool Responds(IntPtr window)
        {
            // A cross-process WM_NULL must reach the WPF window's message loop.
            // Abort if the receiving thread hangs or the window is destroyed.
            UIntPtr result;
            return SendMessageTimeout(window, 0, UIntPtr.Zero, IntPtr.Zero, 0x22, 5000, out result) != IntPtr.Zero;
        }
    }
}
'@
    }
    $start = New-Object Diagnostics.ProcessStartInfo
    $start.FileName = $exe
    $start.WorkingDirectory = $runtime
    $start.UseShellExecute = $false
    $process = [Diagnostics.Process]::Start($start)
    $report.process_id = $process.Id
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $process.Refresh()
        if ($process.HasExited) { throw "Application exited during startup (code $($process.ExitCode))." }
        $window = $process.MainWindowHandle
        $title = $process.MainWindowTitle
        $class = [TpmsRelease.WindowProbe]::ClassName($window)
        if ($title -like '*TPMS Studio' -and $class.StartsWith('HwndWrapper[') -and
            [TpmsRelease.WindowProbe]::Responds($window)) { break }
        if ($timer.Elapsed.TotalSeconds -ge 90) {
            throw "No responsive WPF main window within 90 s. Title '$title', class '$class'."
        }
        Start-Sleep -Milliseconds 200
    } while ($true)
    $report.window_title = $title
    $report.window_class = $class
    $report.window_responded = $true
    $report.startup_ms = $timer.ElapsedMilliseconds

    if (-not $process.CloseMainWindow() -or -not $process.WaitForExit(15000)) {
        throw 'Application did not close normally after its main window received WM_CLOSE.'
    }
    $report.exit_code = $process.ExitCode
    if ($process.ExitCode -ne 0) { throw "Application exited with code $($process.ExitCode)." }
    $report.passed = $true
    Write-Output "TPMS Studio $ExpectedVersion opened its WPF window, responded and exited normally."
} catch {
    $report.error = $_.Exception.Message
    throw
} finally {
    try {
        if ($null -ne $process) {
            if (-not $process.HasExited) {
                $process.Kill()
                [void]$process.WaitForExit(5000)
            }
            $process.Dispose()
        }
    } finally {
        $json = $report | ConvertTo-Json -Depth 4
        [IO.File]::WriteAllText((Join-Path $results.FullName 'studio-startup.json'), $json, [Text.UTF8Encoding]::new($false))
    }
}
