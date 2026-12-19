param(
    [string]$Exe = "",
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$Key = 'HKCU:\Software\Classes\*\shell\NyaImageToolGui'

if ($Uninstall) {
    if (Test-Path -LiteralPath $Key) {
        Remove-Item -LiteralPath $Key -Recurse -Force
        Write-Host "Removed context menu: $Key"
    } else {
        Write-Host "Context menu is not installed."
    }
    exit 0
}

if ([string]::IsNullOrWhiteSpace($Exe)) {
    $Candidates = @(
        (Join-Path $PSScriptRoot '..\nyaimagetool_test_gui\NyaImageTool.Gui.exe'),
        (Join-Path $PSScriptRoot '..\NyaImageTool.Gui\bin\Release\net10.0\NyaImageTool.Gui.exe'),
        (Join-Path $PSScriptRoot '..\NyaImageTool.Gui\bin\Debug\net10.0\NyaImageTool.Gui.exe')
    )
    $Exe = $Candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
}

if ([string]::IsNullOrWhiteSpace($Exe) -or !(Test-Path -LiteralPath $Exe)) {
    throw "NyaImageTool.Gui.exe not found. Pass -Exe <path> or run tools\publish-gui.ps1 first."
}

$Exe = (Resolve-Path -LiteralPath $Exe).Path

New-Item -Path $Key -Force | Out-Null
Set-ItemProperty -Path $Key -Name 'MUIVerb' -Value 'Открыть в NyaImageTool GUI'
Set-ItemProperty -Path $Key -Name 'Icon' -Value "`"$Exe`",0"
New-Item -Path (Join-Path $Key 'command') -Force | Out-Null
Set-ItemProperty -Path (Join-Path $Key 'command') -Name '(default)' -Value "`"$Exe`" `"%1`""

Write-Host "Installed context menu for files: $Key"
Write-Host "Command: `"$Exe`" `"%1`""
