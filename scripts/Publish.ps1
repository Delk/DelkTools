[CmdletBinding()]
param(
    [string]$OutputRoot = (Join-Path $PSScriptRoot '../artifacts'),
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$localSdk = Join-Path $repo '.sdk/dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $localSdk) { $localSdk } else { 'dotnet' }
$publish = Join-Path ([IO.Path]::GetFullPath($OutputRoot)) 'DelkTools-win-x64'
$project = Join-Path $repo 'src/DelkTools/DelkTools.csproj'

& $dotnet publish $project -c Release -r win-x64 --self-contained true -o $publish -p:DebugType=None
if ($LASTEXITCODE -ne 0) { throw 'DelkTools 发布失败。' }
Copy-Item -LiteralPath (Join-Path $repo 'README.md') -Destination $publish
Copy-Item -LiteralPath (Join-Path $repo 'THIRD-PARTY.md') -Destination $publish
Copy-Item -LiteralPath (Join-Path $repo 'docs/功能与限制.md') -Destination $publish

$assets = Get-Content -Raw -LiteralPath (Join-Path $repo 'src/DelkTools/obj/project.assets.json') | ConvertFrom-Json
$dependencies = Get-Content -Raw -LiteralPath (Join-Path $publish 'DelkTools.deps.json') | ConvertFrom-Json
$packagePaths = @{}
foreach ($package in $assets.libraries.PSObject.Properties) { $packagePaths[$package.Name] = $package.Value.path }
foreach ($runtime in $dependencies.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'runtimepack.*' }) {
    $name = $runtime.Substring('runtimepack.'.Length)
    $packagePaths[$name] = $name.ToLowerInvariant()
}
$licenseRoot = Join-Path $publish '许可证'
New-Item -ItemType Directory -Path $licenseRoot -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repo 'licenses/Microsoft-MIT.txt') -Destination $licenseRoot
foreach ($root in $assets.packageFolders.PSObject.Properties.Name) {
    foreach ($package in $packagePaths.GetEnumerator()) {
        $source = Join-Path $root $package.Value
        if (!(Test-Path -LiteralPath $source)) { continue }
        $files = Get-ChildItem -File -LiteralPath $source | Where-Object Name -match '^(license|third-party-notices)(\.txt|\.md)?$'
        if (!$files) { continue }
        $destination = Join-Path $licenseRoot (($package.Key -replace '/', '-'))
        New-Item -ItemType Directory -Path $destination -Force | Out-Null
        $files | Copy-Item -Destination $destination
    }
}

if ($Zip) {
    $parent = Split-Path -Parent $publish
    $temporary = Join-Path $parent ("DelkTools-{0}.tmp" -f [guid]::NewGuid())
    $archive = Join-Path $parent 'DelkTools-win-x64.zip'
    try {
        [IO.Compression.ZipFile]::CreateFromDirectory($publish, $temporary, [IO.Compression.CompressionLevel]::Optimal, $true)
        [IO.File]::Move($temporary, $archive, $true)
        Get-FileHash -LiteralPath $archive -Algorithm SHA256
    }
    finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
    }
}

Get-Item -LiteralPath (Join-Path $publish 'DelkTools.exe')
