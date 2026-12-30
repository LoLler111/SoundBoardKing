# Builds the SbkMicFx APO with the Visual Studio C++ tools.
#   artifacts\native\x64\<Configuration>\SbkMicFx.dll
#   artifacts\native-tests\x64\MicFxHarness.exe   (with -Tests)
param(
    [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
    [switch]$Tests
)

$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 `
    -find 'MSBuild\**\Bin\amd64\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'Visual Studio C++ build tools not found.' }

# Fingerprint of the module's sources, stored in the DLL (SbkMicFx.rc): the app asks to reinstall the
# module only when this changes. Line endings do not count, they depend on the git checkout.
function Get-SourceHash([string]$folder) {
    $names = [string[]](Get-ChildItem $folder -File |
        Where-Object { $_.Extension -in '.cpp', '.h', '.def', '.rc', '.vcxproj' } | ForEach-Object Name)
    [Array]::Sort($names, [StringComparer]::Ordinal)
    $text = foreach ($name in $names) {
        "$name`n" + [IO.File]::ReadAllText((Join-Path $folder $name)).Replace("`r`n", "`n")
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($text -join "`n"))
    return -join ($hash[0..7] | ForEach-Object { $_.ToString('x2') })
}

function Build([string]$project, [string]$configuration, [string[]]$properties = @()) {
    & $msbuild $project -p:Configuration=$configuration -p:Platform=x64 @properties -nologo -v:minimal
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $project ($LASTEXITCODE)." }
}

Build "$PSScriptRoot\native\SbkMicFx\SbkMicFx.vcxproj" $Configuration "-p:SbkSourceHash=$(Get-SourceHash "$PSScriptRoot\native\SbkMicFx")"
if ($Tests) {
    Build "$PSScriptRoot\native\SbkMicFx.Tests\MicFxHarness.vcxproj" 'Release'
}
