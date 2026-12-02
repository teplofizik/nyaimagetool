param(
    [string]$TestRoot = "F:\TEMP\Images",
    [string]$Configuration = "Debug",
    [string]$Filter = ""
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path $PSScriptRoot -Parent
$env:NYAIMAGETOOL_TEST_ROOT = $TestRoot
$env:NYAIMAGETOOL_IMAGES = $TestRoot

# Keep test scratch files on the RAM disk when it is available (faster and
# avoids SSD wear). Tests use Path.GetTempPath(), so TEMP/TMP are enough.
$RamDisk = "T:\"
if (Test-Path $RamDisk) {
    $TempRoot = Join-Path $RamDisk "nyafs-temp"
    # The RAM disk is small: start from an empty scratch directory every run.
    if (Test-Path $TempRoot) {
        Remove-Item (Join-Path $TempRoot "*") -Recurse -Force -ErrorAction SilentlyContinue
    }
    New-Item -ItemType Directory -Path $TempRoot -Force | Out-Null
    $env:TEMP = $TempRoot
    $env:TMP = $TempRoot
}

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

    # Leave the RAM disk clean even when tests failed or were interrupted.
    if ($TempRoot -and (Test-Path $TempRoot))
    {
        Remove-Item (Join-Path $TempRoot "*") -Recurse -Force -ErrorAction SilentlyContinue
    }
}
