[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug',
    [switch] $SkipBrowserInstall,
    [string] $Filter
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'tests/AzureArchitecture.Tests/AzureArchitecture.Tests.csproj'

& dotnet build $project --configuration $Configuration --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $SkipBrowserInstall) {
    & dotnet run --project $project --configuration $Configuration --no-build --no-launch-profile -- install-chromium
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$testArguments = @('test', $project, '--configuration', $Configuration, '--no-build', '--nologo')
if ($Filter) { $testArguments += @('--filter', $Filter) }
& dotnet @testArguments
exit $LASTEXITCODE
