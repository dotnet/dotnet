param ( 
    [Parameter(Mandatory)]
    [string] $DotnetInstallDir,
    # Runtime version bundled with the SDK that runs the build (BundledNETCoreAppPackageVersion),
    # so the x86 runtime matches the x64 one.
    [Parameter(Mandatory)]
    [string] $RuntimeVersion
)

Write-Host "Installing additional dotnet runtimes for integration tests."

$eng = $PSScriptRoot
. $eng/common/tools.ps1

# .NET 12 no longer ships a Windows x86 SDK, so install the x86 runtime instead. It contains everything
# the integration tests use: dotnet.exe, hostfxr and Microsoft.NETCore.App.
$architectures = @("x86")

foreach ($architecture in $architectures) {
    # The folder keeps its historical name because the integration tests look for it.
    $dotnetRoot = "$DotnetInstallDir/dotnet-sdk-$architecture"

    InstallDotNet -dotnetRoot $dotnetRoot -version $RuntimeVersion -architecture $architecture -runtime 'dotnet' -runtimeSourceFeed $runtimeSourceFeed -runtimeSourceFeedKey $runtimeSourceFeedKey -noPath
}