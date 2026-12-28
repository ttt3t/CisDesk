param(
    [switch]$SkipTests
)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
$localSdk = Join-Path $PSScriptRoot 'Packages\dotnet'
if (Test-Path -LiteralPath (Join-Path $localSdk 'dotnet.exe')) {
    $env:DOTNET_ROOT = $localSdk
    $env:PATH = "$localSdk;$env:PATH"
    $env:DOTNET_CLI_HOME = Join-Path $PSScriptRoot 'Packages'
    $env:NUGET_PACKAGES = Join-Path $env:DOTNET_CLI_HOME 'nuget'
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
$env:DOTNET_NOLOGO = '1'
$target = 'AppPackages\CisDesk-win-x64'
$common = @('-c', 'Release', '-p:RuntimeIdentifiers=win-x64', '-r', 'win-x64', '--no-restore', '-p:UseSharedCompilation=false')
dotnet restore PixelViewer.sln -p:RuntimeIdentifiers=win-x64 -r win-x64 --locked-mode
if ($LASTEXITCODE) { throw 'Could not restore locked dependencies.' }
if (!$SkipTests) {
    dotnet test Cis.Tests @common
    if ($LASTEXITCODE) { throw 'CIS regression failed.' }
    dotnet test PixelViewer.Test @common
    if ($LASTEXITCODE) { throw 'Viewer regression failed.' }
    dotnet build Cis.UiTests @common
    if ($LASTEXITCODE) { throw 'Could not compile the UI checks.' }
    dotnet Cis.UiTests/bin/Release/net11.0/win-x64/Cis.UiTests.dll Packages/qa
    if ($LASTEXITCODE) { throw 'Offline workspace UI checks failed.' }
}
dotnet publish Cis.Desktop/CisDesk.csproj @common --self-contained true -p:PublishTrimmed=false -p:CopyOutputSymbolsToPublishDirectory=false -p:DebugType=None -p:DebugSymbols=false -p:PathMap="$PSScriptRoot=/_/CisDesk" -o $target
if ($LASTEXITCODE) { throw 'Publishing failed. Close the running application before rebuilding.' }
Copy-Item -LiteralPath 'LICENSE.md', 'CIS-Guide.md', 'CIS-Validation.md' -Destination $target
Write-Output (Resolve-Path -LiteralPath "$target\CisDesk.exe").Path
