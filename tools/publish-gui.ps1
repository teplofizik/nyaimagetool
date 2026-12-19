param(
    [string]$SourceRoot = (Split-Path $PSScriptRoot),
    [string]$Output = $null,
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [switch]$FrameworkDependent
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($Output)) {
    $Output = Join-Path (Split-Path $SourceRoot) 'nyaimagetool_test_gui'
}

$Solution = Join-Path $SourceRoot 'NyaImageTool.sln'
$GuiProject = Join-Path $SourceRoot 'NyaImageTool.Gui\NyaImageTool.Gui.csproj'
$BuildDir = Join-Path $SourceRoot "NyaImageTool\bin\$Configuration\net10.0"
$PluginSource = Join-Path $BuildDir 'plugins'

if (!(Test-Path -LiteralPath $Solution)) { throw "Solution not found: $Solution" }
if (!(Test-Path -LiteralPath $GuiProject)) { throw "GUI project not found: $GuiProject" }

Write-Host "Source: $SourceRoot"
Write-Host "Output: $Output"
Write-Host "Build:  $Configuration / $Runtime / self-contained=$(!$FrameworkDependent)"

Write-Host 'Building solution...'
& dotnet build $Solution -c $Configuration -maxcpucount:1
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }

Write-Host 'Publishing GUI...'
$PublishArgs = @(
    'publish', $GuiProject,
    '-c', $Configuration,
    '-r', $Runtime,
    '-o', $Output,
    '--self-contained', $(if ($FrameworkDependent) { 'false' } else { 'true' })
)
& dotnet @PublishArgs
if ($LASTEXITCODE -ne 0) { throw "Publish failed with exit code $LASTEXITCODE" }

Write-Host 'Copying plugins...'
$PluginDestination = Join-Path $Output 'plugins'
if (Test-Path -LiteralPath $PluginDestination) {
    Remove-Item -LiteralPath $PluginDestination -Recurse -Force
}
if (!(Test-Path -LiteralPath $PluginSource)) {
    throw "Plugin build output not found: $PluginSource"
}
Copy-Item -LiteralPath $PluginSource -Destination $PluginDestination -Recurse -Force

Write-Host 'Copying docs and helper scripts...'
$DocsDestination = Join-Path $Output 'docs'
if (Test-Path -LiteralPath $DocsDestination) { Remove-Item -LiteralPath $DocsDestination -Recurse -Force }
$DocsSource = Join-Path $SourceRoot 'docs'
if (Test-Path -LiteralPath $DocsSource) {
    Copy-Item -LiteralPath $DocsSource -Destination $DocsDestination -Recurse -Force
}

$Extra = @(
    (Join-Path $SourceRoot 'readme.md'),
    (Join-Path $SourceRoot 'todo.md'),
    (Join-Path $SourceRoot 'LICENSE'),
    (Join-Path $SourceRoot 'tools\install-gui-context.ps1')
)
foreach ($File in $Extra) {
    if (Test-Path -LiteralPath $File) {
        Copy-Item -LiteralPath $File -Destination $Output -Force
    }
}

$ExeName = if ($Runtime -like 'win*') { 'NyaImageTool.Gui.exe' } else { 'NyaImageTool.Gui' }
$ExePath = Join-Path $Output $ExeName
Write-Host ''
Write-Host 'Done.'
Write-Host "Application: $ExePath"
Write-Host "Plugins:     $PluginDestination"
if ($Runtime -like 'win*') {
    Write-Host "Context menu: $Output\install-gui-context.ps1 -Exe `"$ExePath`""
}
