param([string]$EvidenceDirectory, [switch]$SkipImageBuild)
$ErrorActionPreference = 'Stop'
$vrTools = $PSScriptRoot
$vrRepo = (Resolve-Path (Join-Path $vrTools '..\..')).Path
if (-not $EvidenceDirectory) { $EvidenceDirectory = Join-Path (Split-Path $vrRepo) ('.review-evidence\linux-vr\build-' + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)) }
New-Item -ItemType Directory -Path $EvidenceDirectory -Force | Out-Null
$EvidenceDirectory = (Resolve-Path $EvidenceDirectory).Path
$vrDocker = (Get-Command docker -ErrorAction SilentlyContinue).Source
if (-not $vrDocker) { $vrDocker = Join-Path $env:LOCALAPPDATA 'Programs\DockerDesktop\resources\bin\docker.exe' }
if (-not (Test-Path -LiteralPath $vrDocker)) { throw 'Docker Desktop is required on the build machine.' }
$env:PATH = (Split-Path $vrDocker) + ';' + $env:PATH
$vrIdentity = [Guid]::NewGuid().ToString('N')
$vrImage = 'pitcrew-vr-builder:jammy'
$vrDependencies = $null; $vrContainer = $null
function Invoke-VrDocker([string[]]$Arguments, [string]$LogName) {
    $vrPrevious = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { & $vrDocker @Arguments 2>&1 | ForEach-Object { $_.ToString() } | Tee-Object -FilePath (Join-Path $EvidenceDirectory $LogName); $vrExit = $LASTEXITCODE }
    finally { $ErrorActionPreference = $vrPrevious }
    if ($vrExit -ne 0) { throw ('Docker failed: ' + ($Arguments -join ' ')) }
}
try {
    $vrInputs = @('host.cpp','build.sh','vendor\openvr.h','vendor\OpenVR-LICENSE.txt','bin\linux-x64\libopenvr_api.so')
    $vrManifest = @($vrInputs | ForEach-Object { [ordered]@{path=$_.Replace('\','/');sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $vrTools $_)).Hash.ToLowerInvariant()} })
    $vrManifest | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'source-manifest.json') -Encoding UTF8
    if (-not $SkipImageBuild) {
        $vrDependencies = (& $vrDocker run --detach --rm --user root --label "pitcrew.vr.build=$vrIdentity" --memory 2g --cpus 2 --network bridge --mount "type=bind,source=$vrTools,target=/build,readonly" pitcrew-sdl2-builder:2.32.10-jammy sleep infinity).Trim()
        if ($LASTEXITCODE -ne 0 -or $vrDependencies -notmatch '^[0-9a-f]{64}$') { throw 'Cannot create the private VR dependency builder.' }
        Invoke-VrDocker @('exec', $vrDependencies, 'bash', '/build/install-build-dependencies.sh') 'dependencies.log'
        Invoke-VrDocker @('commit', '--change', 'USER pitcrew', '--change', 'WORKDIR /work', '--change', 'CMD sleep infinity', $vrDependencies, $vrImage) 'image-commit.log'
    }
    & $vrDocker image inspect $vrImage | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'builder-image.json') -Encoding UTF8
    $vrContainer = (& $vrDocker run --detach --rm --label "pitcrew.vr.build=$vrIdentity" --memory 2g --cpus 2 --network none --mount "type=bind,source=$vrTools,target=/build,readonly" --mount "type=bind,source=$EvidenceDirectory,target=/artifacts" $vrImage sleep infinity).Trim()
    if ($LASTEXITCODE -ne 0 -or $vrContainer -notmatch '^[0-9a-f]{64}$') { throw 'Cannot create the private VR compiler.' }
    Invoke-VrDocker @('exec', $vrContainer, 'bash', '/build/build.sh', '/artifacts/output') 'build.log'
    foreach ($vrInput in $vrManifest) { if ((Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $vrTools $vrInput.path)).Hash -ne $vrInput.sha256) { throw 'VR build inputs changed during compilation; retry with a frozen source.' } }
    $vrBinary = Join-Path $vrTools 'bin\linux-x64\pitcrew-vr-host'
    Copy-Item -LiteralPath (Join-Path $EvidenceDirectory 'output\pitcrew-vr-host') -Destination $vrBinary
    $vrHostHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $vrBinary).Hash.ToLowerInvariant()
    $vrClientHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $vrTools 'bin\linux-x64\libopenvr_api.so')).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText((Join-Path $vrTools 'runtime.sha256'), ($vrHostHash + "  bin/linux-x64/pitcrew-vr-host`n" + $vrClientHash + "  bin/linux-x64/libopenvr_api.so`n"), [System.Text.Encoding]::ASCII)
    $vrImageInfo = Get-Content -LiteralPath (Join-Path $EvidenceDirectory 'builder-image.json') -Raw | ConvertFrom-Json
    [ordered]@{ sdk='v2.5.1'; commit='ae46a8dd0172580648c8922658a100439115d3eb'; sdk_archive_sha256='500b6bc63a70161cb1b07fe7d5e498daa5ea067c05165447e516e686167d6dca'; sdk_client_sha256=$vrClientHash; host_sha256=$vrHostHash; host_source_sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $vrTools 'host.cpp')).Hash.ToLowerInvariant(); build_inputs=$vrManifest; builder_image_id=$vrImageInfo[0].Id; compiler=[System.IO.File]::ReadAllLines((Join-Path $EvidenceDirectory 'output\compiler.txt')) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $vrTools 'build-provenance.json') -Encoding UTF8
    Write-Output "Verified native OpenVR host and client: $EvidenceDirectory"
}
finally {
    foreach ($vrOwned in @($vrContainer, $vrDependencies)) {
        if ($vrOwned -match '^[0-9a-f]{64}$') {
            $vrLabels = (& $vrDocker inspect --format '{{json .Config.Labels}}' $vrOwned) | ConvertFrom-Json
            if ($vrLabels.'pitcrew.vr.build' -eq $vrIdentity) { Invoke-VrDocker @('rm', '--force', $vrOwned) ('cleanup-' + $vrOwned.Substring(0, 12) + '.log') }
        }
    }
}
