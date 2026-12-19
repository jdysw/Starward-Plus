#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$Base = 'HEAD',
    [string]$UpstreamRef
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location (Split-Path $PSScriptRoot)
try {
    if ((git rev-parse --is-shallow-repository) -eq 'true') { throw 'Full history required' }
    if (!$UpstreamRef) {
        $url = 'https://github.com/Scighost/Starward.git'
        $line = git ls-remote --exit-code $url refs/heads/main
        $UpstreamRef = ($line -split '\s+')[0]
        if ($UpstreamRef -notmatch '^[0-9a-f]{40}$') { throw 'Invalid upstream SHA' }
        git fetch --quiet --no-tags --no-write-fetch-head $url $UpstreamRef
    }
    $head = git rev-parse --verify --end-of-options "$Base^{commit}"
    $tip = git rev-parse --verify --end-of-options "$UpstreamRef^{commit}"
    $common = git merge-base $head $tip
    $missing = [int](git rev-list --count "$head..$tip")
    $local = [int](git rev-list --count "$tip..$head")
    $ours = @(git diff --name-only $common $head)
    $theirs = @(git diff --name-only $common $tip)
    $overlap = @($theirs | Where-Object { $_ -cin $ours })
    $report = @(
        '## Starward upstream'
        "Plus $head"
        "Upstream $tip"
        "Missing upstream commits: $missing"
        "Plus-only commits: $local"
        "Paths changed on both sides (not confirmed conflicts): $($overlap.Count)"
        if ($missing) {
            "Review https://github.com/Scighost/Starward/compare/$common...$tip"
            $overlap | Select-Object -First 30 | ForEach-Object { '    ' + $_ }
        }
    ) -join "`n`n"
    Write-Host $report
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value $report }
    if ($env:GITHUB_ACTIONS -and $missing) {
        Write-Host "::warning title=Starward upstream::$missing new commits, $($overlap.Count) overlapping paths. Review sync branch."
    }
    [pscustomobject]@{ Missing = $missing; Ahead = $local; Overlap = $overlap; Tip = $tip }
}
finally { Pop-Location }
