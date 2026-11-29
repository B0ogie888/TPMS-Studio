<#
.SYNOPSIS
Builds the static transport and generated Cura protocol used by the Windows CuraEngine 5.11.0 build.
.DESCRIPTION
Supply an x86_64 MinGW-w64 UCRT toolchain, CMake, Ninja and protoc 3.21.12.
Source pins used by this build:
  https://github.com/Ultimaker/libArcus/commit/51982a1b6a0cbafa5c532cde3ab2eb303c0cc84d
  https://github.com/protocolbuffers/protobuf/commit/f0dc78d7e6e331b8c6bb2d5283e06aa26883ca7c (v21.12)
  https://github.com/Ultimaker/CuraEngine/blob/b3c4955847e5ef5d7dce409238a1c81ccacad92c/Cura.proto
The official protoc-21.12-win64.zip has SHA-256 71852a30cf62975358edfcbbff93086e8857a079c8e4d6904881aa968d65c7f9.
The result contains the three compiler include paths and three linker inputs. Compile CuraEngine with
-DARCUS, pass the linker inputs after the engine objects in the returned order, and link -lws2_32.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ToolchainDirectory,
    [Parameter(Mandatory)][string]$ProtobufSource,
    [Parameter(Mandatory)][string]$ArcusSource,
    [Parameter(Mandatory)][string]$ProtocolFile,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$CMake = 'cmake.exe',
    [string]$Ninja = 'ninja.exe',
    [string]$Protoc = 'protoc.exe',
    [ValidateRange(1, 128)][int]$Jobs = 4
)

$ErrorActionPreference = 'Stop'

function Invoke-BuildTool ([string]$Executable, [string[]]$Arguments) {
    & $Executable @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) {
        throw "$Executable exited with code $LASTEXITCODE."
    }
}

$compilerBin = (Resolve-Path -LiteralPath (Join-Path $ToolchainDirectory 'bin')).ProviderPath
$protobuf = (Resolve-Path -LiteralPath $ProtobufSource).ProviderPath
$arcus = (Resolve-Path -LiteralPath $ArcusSource).ProviderPath
$proto = Get-Item -LiteralPath $ProtocolFile
if ($proto.Name -cne 'Cura.proto') {
    throw 'Supply the Cura.proto file from CuraEngine 5.11.0.'
}
$protobufHeaders = Join-Path $protobuf 'src'
$arcusHeaders = Join-Path $arcus 'include'
if (-not (Select-String -Quiet -Pattern '^#define GOOGLE_PROTOBUF_VERSION 3021012$' -LiteralPath (Join-Path $protobufHeaders 'google/protobuf/stubs/common.h'))) {
    throw 'This transport requires the protobuf 3.21.12 sources.'
}
if (-not (Select-String -Quiet -Pattern '^version: "5\.11\.0"$' -LiteralPath (Join-Path $arcus 'conandata.yml'))) {
    throw 'This transport requires the libArcus 5.11.0 sources.'
}
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$generated = Join-Path $destination 'generated'
$objects = Join-Path $destination 'arcus-objects'
$protobufBuild = Join-Path $destination 'build-protobuf'
foreach ($directory in @($generated, $objects)) {
    [void][IO.Directory]::CreateDirectory($directory)
}

$previousPath = $env:PATH
try {
    $env:PATH = "$compilerBin;$previousPath"
    $cmakeExe = (Get-Command -CommandType Application $CMake).Source
    $ninjaExe = (Get-Command -CommandType Application $Ninja).Source
    $protocExe = (Get-Command -CommandType Application $Protoc).Source
    $gcc = Join-Path $compilerBin 'gcc.exe'
    $gxx = Join-Path $compilerBin 'g++.exe'
    $ar = Join-Path $compilerBin 'ar.exe'
    $protocVersion = & $protocExe --version
    if ($LASTEXITCODE -ne 0 -or $protocVersion -ne 'libprotoc 3.21.12') {
        throw "Expected protoc 3.21.12, found '$protocVersion'."
    }
    $descriptor = Join-Path $generated 'Cura.desc'
    Invoke-BuildTool $protocExe @("--proto_path=$($proto.DirectoryName)", "--cpp_out=$generated", "--descriptor_set_out=$descriptor", $proto.FullName)
    if ((Get-FileHash -LiteralPath $descriptor -Algorithm SHA256).Hash -ne '360f7f0476de6e95daa1a5b1598697c97fca2d158ff51bd2711e1a243cd3a18a') {
        throw 'The supplied Cura.proto has a different wire protocol from Cura 5.11.0.'
    }
    Invoke-BuildTool $cmakeExe @(
        '-S', $protobuf, '-B', $protobufBuild, '-G', 'Ninja',
        "-DCMAKE_MAKE_PROGRAM=$ninjaExe", "-DCMAKE_C_COMPILER=$gcc", "-DCMAKE_CXX_COMPILER=$gxx",
        '-DCMAKE_POLICY_VERSION_MINIMUM=3.10', '-DCMAKE_BUILD_TYPE=Release', '-DCMAKE_CXX_FLAGS_RELEASE=-O1 -DNDEBUG',
        '-Dprotobuf_BUILD_TESTS=OFF', '-Dprotobuf_BUILD_PROTOC_BINARIES=OFF', '-Dprotobuf_BUILD_SHARED_LIBS=OFF',
        '-Dprotobuf_WITH_ZLIB=OFF', '-Dprotobuf_INSTALL=OFF'
    )
    Invoke-BuildTool $cmakeExe @('--build', $protobufBuild, '--target', 'libprotobuf', '--parallel', $Jobs)

    $compileFlags = @('-std=c++20', '-O1', '-DNDEBUG', '-I', $protobufHeaders)
    $arcusObjects = foreach ($name in @('Socket', 'SocketListener', 'MessageTypeStore', 'PlatformSocket', 'Error')) {
        $object = Join-Path $objects "$name.o"
        $source = Join-Path $arcus "src/$name.cpp"
        Invoke-BuildTool $gxx ($compileFlags + @('-D_WIN32_WINNT=0x0600', '-include', 'cstdint', '-I', $arcusHeaders, '-c', $source, '-o', $object))
        $object
    }
    $arcusLibrary = Join-Path $destination 'libArcus.a'
    Invoke-BuildTool $ar (@('rcs', $arcusLibrary) + $arcusObjects)
    $protocolObject = Join-Path $generated 'Cura.pb.o'
    Invoke-BuildTool $gxx ($compileFlags + @('-I', $generated, '-c', (Join-Path $generated 'Cura.pb.cc'), '-o', $protocolObject))

    [pscustomobject]@{
        IncludeDirectories = @($arcusHeaders, $protobufHeaders, $generated)
        LinkInputs = @($protocolObject, $arcusLibrary, (Join-Path $protobufBuild 'libprotobuf.a'))
    }
} finally {
    $env:PATH = $previousPath
}
