[CmdletBinding()]
param(
    [ValidateRange(1, 65535)]
    [int] $Port = 5165,
    [ValidateSet('Debug', 'Release')]
    [string] $Configuration = 'Debug',
    [switch] $OpenBrowser
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'tests/AzureArchitecture.Tests/AzureArchitecture.Tests.csproj'
$demoBuild = Join-Path $repo 'artifacts/test-visualiser'
$runArguments = @('run', '--project', $project, '--configuration', $Configuration, '--artifacts-path', $demoBuild,
    '--no-launch-profile', '--', 'serve', $Port.ToString())
if ($OpenBrowser) { $runArguments += '--open-browser' }

& dotnet @runArguments
exit $LASTEXITCODE
