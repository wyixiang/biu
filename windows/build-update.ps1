[CmdletBinding()]
param(
    [string]$RuntimeDirectory = (Join-Path $PSScriptRoot '..\out\windows'),
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'

$runtime = (Resolve-Path -LiteralPath $RuntimeDirectory).ProviderPath
$core = Join-Path $runtime 'mihomo.exe'
if (-not (Test-Path -LiteralPath $core -PathType Leaf)) {
    throw "Mihomo was not found at '$core'. Supply the runtime folder with -RuntimeDirectory."
}

$updates = Join-Path (Split-Path -Parent $PSScriptRoot) 'out\windows-updates'
$stamp = [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss')
$id = $stamp + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$staging = Join-Path $updates ('.building-' + $id)
$publish = Join-Path $staging 'publish'
$build = Join-Path $staging 'sdk'
$release = Join-Path $updates $id
$selfContainedValue = $SelfContained.IsPresent.ToString().ToLowerInvariant()

[void][IO.Directory]::CreateDirectory($staging)
try {
    foreach ($project in @('PersonalTunnel.csproj', 'cli\PersonalTunnel.Cli.csproj')) {
        $publishArgs = @(
            'publish', (Join-Path $PSScriptRoot $project), '-c', 'Release', '-r', 'win-x64'
            '--self-contained', $selfContainedValue, '--nologo', '--artifacts-path', $build, '-o', $publish
        )
        & dotnet @publishArgs
        if ($LASTEXITCODE -ne 0) { throw "Publishing '$project' failed." }
    }

    foreach ($name in @('mihomo.exe', 'GeoIP.dat', 'GeoSite.dat')) {
        $asset = Join-Path $runtime $name
        if ($name -eq 'mihomo.exe' -or (Test-Path -LiteralPath $asset -PathType Leaf)) {
            Copy-Item -LiteralPath $asset -Destination (Join-Path $publish $name)
        }
    }

    foreach ($name in @('PersonalTunnel.exe', 'PersonalTunnel.Cli.exe', 'mihomo.exe')) {
        if (-not (Test-Path -LiteralPath (Join-Path $publish $name) -PathType Leaf)) {
            throw "The build is missing '$name'."
        }
    }

    [IO.Directory]::Move($publish, $release)
    Write-Host "Windows build ready: $release"
}
finally {
    $resolvedStaging = (Resolve-Path -LiteralPath $staging).ProviderPath
    $resolvedUpdates = (Resolve-Path -LiteralPath $updates).ProviderPath
    if ((Split-Path -Parent $resolvedStaging) -eq $resolvedUpdates -and
        (Split-Path -Leaf $resolvedStaging) -eq ('.building-' + $id)) {
        Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
    }
}
