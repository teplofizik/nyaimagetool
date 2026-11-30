param(
    [string]$TestRoot = "F:\TEMP\Images",
    [string]$Configuration = "Debug",
    [string]$Filter = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path $PSScriptRoot -Parent
$env:NYAIMAGETOOL_TEST_ROOT = $TestRoot
$env:NYAIMAGETOOL_IMAGES = $TestRoot

$TestArgs = @("test", (Join-Path $RepoRoot "NyaImageTool.sln"), "-c", $Configuration)
if ($Filter)
{
    $TestArgs += @("--filter", $Filter)
}

Push-Location $RepoRoot
try
{
    & dotnet @TestArgs
    exit $LASTEXITCODE
}
finally
{
    Pop-Location
}
