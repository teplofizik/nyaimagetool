param(
    [string]$TestRoot = "F:\NYAFS\Images",
    [string]$Configuration = "Debug",
    [string]$Filter = "",
    [string]$TempDir = "",
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path $PSScriptRoot -Parent
$env:NYAIMAGETOOL_TEST_ROOT = $TestRoot
$env:NYAIMAGETOOL_IMAGES = $TestRoot

$RamDisk = "T:\"
$LockFile = $null
$TempRoot = $null
$Locked = $false

# Pick the scratch directory. Each parallel session should pass -TempDir with a
# unique path (e.g. T:\nyafs-temp-b) so runs never delete each other's files.
if (Test-Path $RamDisk) {
    $TempRoot = if ($TempDir) { $TempDir } else { Join-Path $RamDisk "nyafs-temp" }

    # One full test run at a time: the shared output directory and the RAM disk
    # are not safe for concurrent builds/runs (a second build replaces DLLs under
    # the running testhost and both runs clean the same TEMP).
    $LockFile = Join-Path $RamDisk "nyafs-test.lock"
    if (Test-Path -LiteralPath $LockFile) {
        $OwnerAlive = $false
        try {
            $Parts = (Get-Content -LiteralPath $LockFile -ErrorAction Stop) -split '\|'
            $OwnerPid = [int]$Parts[0]
            $Started = [datetime]::Parse($Parts[2], [Globalization.CultureInfo]::InvariantCulture)
            $OwnerAlive = (((Get-Date) - $Started).TotalHours -lt 3) -and
                [bool](Get-Process -Id $OwnerPid -ErrorAction SilentlyContinue)
        } catch { $OwnerAlive = $false }

        if ($OwnerAlive -and -not $Force) {
            Write-Host "Another test run is active:"
            Write-Host ("  " + (Get-Content -LiteralPath $LockFile -Raw).Trim())
            Write-Host "Wait for it to finish or pass -Force to override."
            exit 2
        }
        Remove-Item -LiteralPath $LockFile -Force -ErrorAction SilentlyContinue
    }

    $Owner = "$PID|$([Environment]::UserName)|$((Get-Date).ToString('o'))|$TempRoot"
    Set-Content -LiteralPath $LockFile -Value $Owner -Encoding ASCII
    $Locked = $true
}

if ($TempRoot) {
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

    # Release the lock only when we still own it.
    if ($Locked -and $LockFile -and (Test-Path -LiteralPath $LockFile)) {
        try {
            $OwnerPid = [int](((Get-Content -LiteralPath $LockFile -Raw) -split '\|')[0])
            if ($OwnerPid -eq $PID) {
                Remove-Item -LiteralPath $LockFile -Force -ErrorAction SilentlyContinue
            }
        } catch { }
    }
}
