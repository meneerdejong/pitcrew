param([string]$EvidenceDirectory, [switch]$SkipImageBuild)
$ErrorActionPreference = 'Stop'
$sdlTools = $PSScriptRoot
$sdlRepo = (Resolve-Path (Join-Path $sdlTools '..\..')).Path
if (-not $EvidenceDirectory) { $EvidenceDirectory = Join-Path (Split-Path $sdlRepo) ('.review-evidence\linux\sdl-build-' + [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)) }
New-Item -ItemType Directory -Path $EvidenceDirectory -Force | Out-Null
$EvidenceDirectory = (Resolve-Path $EvidenceDirectory).Path
$sdlDocker = (Get-Command docker -ErrorAction SilentlyContinue).Source
if (-not $sdlDocker) { $sdlDocker = Join-Path $env:LOCALAPPDATA 'Programs\DockerDesktop\resources\bin\docker.exe' }
if (-not (Test-Path -LiteralPath $sdlDocker)) { throw 'Docker Desktop CLI is required on this build machine.' }
$env:PATH = (Split-Path $sdlDocker) + ';' + $env:PATH
$sdlIdentity = [Guid]::NewGuid().ToString('N')
$sdlBase = 'ubuntu:22.04'
$sdlImage = 'pitcrew-sdl2-builder:2.32.10-jammy'
$sdlDependencyContainer = $null
$sdlContainer = $null
function Invoke-SdlDocker([string[]]$Arguments, [string]$LogName) {
    # Windows PowerShell 5.1 wraps normal Docker progress on stderr in ErrorRecords.
    # Decide success from its exit code, preserving progress as plain log text.
    $sdlPreviousPreference = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $sdlDocker @Arguments 2>&1 | ForEach-Object { $_.ToString() } | Tee-Object -FilePath (Join-Path $EvidenceDirectory $LogName)
        $sdlExit = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $sdlPreviousPreference }
    if ($sdlExit -ne 0) { throw ('Docker failed: ' + ($Arguments -join ' ')) }
}
$sdlArchive = Join-Path $EvidenceDirectory 'SDL2-2.32.10.tar.gz'
Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/libsdl-org/SDL/releases/download/release-2.32.10/SDL2-2.32.10.tar.gz' -OutFile $sdlArchive
if ((Get-FileHash -Algorithm SHA256 -LiteralPath $sdlArchive).Hash -ne '5F5993C530F084535C65A6879E9B26AD441169B3E25D789D83287040A9CA5165') { throw 'Official SDL2 source SHA256 mismatch.' }
try {
    if (-not $SkipImageBuild) {
        # The native C dependency does not need an SDK. Build on the supported older
        # glibc baseline, independently of the newer distribution used by .NET tests.
        Invoke-SdlDocker @('pull', $sdlBase) 'base-image-pull.log'
        $sdlDependencyContainer = (& $sdlDocker run --detach --rm --user root --label "pitcrew.sdl.build=$sdlIdentity" --memory 2g --cpus 2 --network bridge --mount "type=bind,source=$sdlTools,target=/build,readonly" $sdlBase 'sleep' 'infinity').Trim()
        if ($LASTEXITCODE -ne 0 -or $sdlDependencyContainer -notmatch '^[0-9a-f]{64}$') { throw 'Cannot create the private native dependency builder.' }
        Invoke-SdlDocker @('exec', $sdlDependencyContainer, 'bash', '/build/install-build-dependencies.sh') 'builder-dependencies.log'
        Invoke-SdlDocker @('commit', '--change', 'USER pitcrew', '--change', 'WORKDIR /work', '--change', 'CMD sleep infinity', $sdlDependencyContainer, $sdlImage) 'builder-image.log'
    }
    & $sdlDocker image inspect $sdlBase | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'base-image.json') -Encoding UTF8
    & $sdlDocker image inspect $sdlImage | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'builder-image.json') -Encoding UTF8
    $sdlContainer = (& $sdlDocker run --detach --rm --label "pitcrew.sdl.build=$sdlIdentity" --memory 2g --cpus 2 --network none --mount "type=bind,source=$sdlTools,target=/build,readonly" --mount "type=bind,source=$sdlArchive,target=/source/SDL2.tar.gz,readonly" --mount "type=bind,source=$EvidenceDirectory,target=/artifacts" $sdlImage 'sleep' 'infinity').Trim()
    if ($LASTEXITCODE -ne 0 -or $sdlContainer -notmatch '^[0-9a-f]{64}$') { throw 'Cannot create the private SDL2 builder.' }
    Invoke-SdlDocker @('exec', $sdlContainer, 'bash', '/build/build.sh', '/source/SDL2.tar.gz', '/artifacts/output') 'build.log'
    $sdlOutput = Join-Path $sdlTools 'bin\linux-x64'
    New-Item -ItemType Directory -Path $sdlOutput -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $EvidenceDirectory 'output\libSDL2-2.0.so.0') -Destination (Join-Path $sdlOutput 'libSDL2-2.0.so.0')
    Copy-Item -LiteralPath (Join-Path $EvidenceDirectory 'output\SDL2.txt') -Destination (Join-Path $sdlRepo 'PitCrew.Linux\Licenses\SDL2.txt')
    Copy-Item -LiteralPath (Join-Path $EvidenceDirectory 'output\SDL2-HIDAPI-BSD.txt') -Destination (Join-Path $sdlRepo 'PitCrew.Linux\Licenses\SDL2-HIDAPI-BSD.txt')
    $sdlArtifactHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $sdlOutput 'libSDL2-2.0.so.0')).Hash.ToLowerInvariant()
    [System.IO.File]::WriteAllText((Join-Path $sdlTools 'runtime.sha256'), ($sdlArtifactHash + "  bin/linux-x64/libSDL2-2.0.so.0`n"), [System.Text.Encoding]::ASCII)
    $sdlBuilderInfo = Get-Content -LiteralPath (Join-Path $EvidenceDirectory 'builder-image.json') -Raw | ConvertFrom-Json
    $sdlProvenance = [ordered]@{
        version = '2.32.10'; artifact_sha256 = $sdlArtifactHash
        source_sha256 = '5f5993c530f084535c65a6879e9b26ad441169b3e25d789d83287040a9ca5165'
        source_url = 'https://github.com/libsdl-org/SDL/releases/download/release-2.32.10/SDL2-2.32.10.tar.gz'
        source_commit = '5d249570393f7a37e037abf22cd6012a4cc56a71'; source_modifications = 'none'
        build_variant = 'shared audio/joystick/haptic; video/render/tests/dummy/disk disabled; Ubuntu22.04 build baseline'
        builder_image_id = $sdlBuilderInfo[0].Id; base_image_id = $sdlBuilderInfo[0].Parent
        build_input_packages = [System.IO.File]::ReadAllLines((Join-Path $EvidenceDirectory 'output\build-input-packages.txt'))
    }
    $sdlProvenance | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $sdlTools 'build-provenance.json') -Encoding UTF8
    Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $sdlOutput 'libSDL2-2.0.so.0'), (Join-Path $sdlRepo 'PitCrew.Linux\Licenses\SDL2.txt') | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $EvidenceDirectory 'artifact-hashes.json') -Encoding UTF8
    Write-Output "Verified local SDL2 artifact and evidence: $EvidenceDirectory"
}
finally {
    foreach ($sdlOwnedContainer in @($sdlContainer, $sdlDependencyContainer)) {
        if ($sdlOwnedContainer -match '^[0-9a-f]{64}$') {
            $sdlLabels = (& $sdlDocker inspect --format '{{json .Config.Labels}}' $sdlOwnedContainer) | ConvertFrom-Json
            $sdlOwner = $sdlLabels.'pitcrew.sdl.build'
            if ($sdlOwner -eq $sdlIdentity) { Invoke-SdlDocker @('rm', '--force', $sdlOwnedContainer) ('container-cleanup-' + $sdlOwnedContainer.Substring(0, 12) + '.log') }
        }
    }
}
