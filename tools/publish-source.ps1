# Puts the source of one App commit in the public repository github.com/meneerdejong/pitcrew (9 December 2026, PitCrew is
# GPL-3.0). The public repository gets one snapshot commit per run: the files of that commit, never the private history on
# Matrix (it holds things that are not for publication). Windows PowerShell 5.1:
#   powershell -ExecutionPolicy Bypass -File tools\publish-source.ps1 [-Commit main] [-Branch main] [-Message "PitCrew 0.8.9"] [-Push]
# -Branch is the branch of the public repository: main for PitCrew, pitcrew-rust for PitCrew RUST (-Commit pitcrew-rust).
# Without -Push it only prepares the snapshot in a temporary clone and shows what changed.
param(
    [string]$Commit = 'main',
    [string]$Branch = 'main',
    [string]$Message = '',
    [string]$Remote = 'https://github.com/meneerdejong/pitcrew.git',
    [switch]$Push
)
$ErrorActionPreference = 'Stop'
$app = Split-Path -Parent (Split-Path -Parent $PSCommandPath)
$sha = (git -C $app rev-parse --short $Commit).Trim()
if (-not $Message) { $Message = "PitCrew source at $sha" }

$work = Join-Path $env:TEMP ("pitcrew-public-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
New-Item -ItemType Directory $work | Out-Null
# Through cmd: Windows PowerShell 5.1 turns git's "repository not found" on stderr into a terminating error
cmd /c "git clone -q `"$Remote`" `"$work\repo`" 2>nul"
if (-not (Test-Path "$work\repo\.git")) { git init -q -b main "$work\repo" }
$repo = "$work\repo"
if ($Branch -ne 'main') {
    # An existing public branch gets its next snapshot; a new one starts from the public main
    if (git -C $repo branch -r --list "origin/$Branch") { git -C $repo switch -q $Branch } else { git -C $repo switch -q -c $Branch }
}

# Replace the tree by the files of the commit (the archive holds tracked files only)
Get-ChildItem $repo -Force | Where-Object { $_.Name -ne '.git' } | Remove-Item -Recurse -Force
git -C $app archive --format=tar -o "$work\src.tar" $Commit
tar -xf "$work\src.tar" -C $repo
if (-not (Test-Path "$repo\LICENSE")) { throw 'The commit has no LICENSE: not published.' }

git -C $repo add -A
$changes = git -C $repo status --short
if (-not $changes) { Write-Output 'Nothing changed since the last published snapshot.'; return }
Write-Output ("{0} files changed" -f ($changes | Measure-Object).Count)
# The public commits carry GitHub's no-reply address, not the private one
git -C $repo -c user.name=Andre -c user.email=meneerdejong@users.noreply.github.com commit -q -m $Message
if ($Push) {
    git -C $repo push -q -u $Remote $Branch
    if ($LASTEXITCODE -ne 0) { throw 'The push failed: nothing was published' }
    Write-Output "Published $sha to $Remote ($Branch)"
} else {
    Write-Output "Prepared in $repo (not pushed; run again with -Push)."
}
