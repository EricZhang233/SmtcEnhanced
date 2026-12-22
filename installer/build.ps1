param(
    [Parameter(Mandatory)][string]$DestinationDirectory,
    [switch]$VerifyRecovery
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DestinationDirectory)
$workspace = [IO.Directory]::CreateTempSubdirectory('SmtcEnhanced-ESI-')
try {
    $build = Join-Path $workspace.FullName 'build'
    $artifacts = Join-Path $workspace.FullName 'artifacts'
    dotnet build (Join-Path $PSScriptRoot '../SmtcEnhanced.csproj') -c Release --artifacts-path $artifacts --output $build | Out-Host

    $payload = [IO.Directory]::CreateDirectory((Join-Path $workspace.FullName 'payload')).FullName
    Copy-Item -LiteralPath (Join-Path $build 'SmtcEnhanced.exe') -Destination $payload

    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    $visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$visualStudio) { throw 'Visual C++ x64 build tools are required for the Quick Settings card.' }
    Import-Module (Join-Path $visualStudio 'Common7/Tools/Microsoft.VisualStudio.DevShell.dll')
    Enter-VsDevShell -VsInstallPath $visualStudio -SkipAutomaticLocation -DevCmdArguments '-arch=x64 -host_arch=x64' | Out-Null
    $cppWinRt = Join-Path $env:WindowsSdkDir ('Include\' + $env:WindowsSDKVersion.TrimEnd('\') + '\cppwinrt')
    $adapterSource = Join-Path $PSScriptRoot '../QuickSettingsCard.cpp'
    $adapterPath = Join-Path $payload 'SmtcEnhancedQuickSettings.dll'
    & cl.exe /nologo /utf-8 /std:c++20 /EHsc /O2 /MT /LD "/I$cppWinRt" "/Fo$build\QuickSettingsCard.obj" "/Fe$adapterPath" `
        $adapterSource /link runtimeobject.lib ole32.lib oleaut32.lib user32.lib advapi32.lib "/IMPLIB:$build\QuickSettingsCard.lib" | Out-Host

    $settings = @{
        Builder = Join-Path $PSScriptRoot 'build-setup.ps1'
        Config = Join-Path $PSScriptRoot 'installer.yaml'
        PayloadPath = $payload
        DestinationPath = Join-Path $destination 'SmtcEnhanced_Setup_{version}.exe'
        VerifyRecovery = $VerifyRecovery
    }
    & (Join-Path $PSScriptRoot 'BuildDependentSetup.ps1') @settings
} finally {
    $workspace.Refresh()
    if ($workspace.Exists -and $workspace.Parent.FullName -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        !($workspace.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $workspace.FullName -Recurse -Force
    }
}
