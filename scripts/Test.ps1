[CmdletBinding()]
param([switch]$LiveWinget)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$localSdk = Join-Path $repo '.sdk/dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localSdk) { $localSdk } else { 'dotnet' }
foreach ($suite in @('Network.Tests', 'Files.Tests', 'DelkTools.SystemTools', 'ManagementChecks')) {
    $arguments = @('run', '--project', (Join-Path $repo "tests/$suite"), '-c', 'Release')
    if ($LiveWinget -and $suite -eq 'ManagementChecks') { $arguments += @('--', '--live-winget') }
    Write-Output "测试 $suite"
    & $dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "$suite 测试失败。" }
}
