#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Tag,
    [Parameter(Mandatory)][string]$Repository,
    [Parameter(Mandatory)][string]$ArtifactsDirectory,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{40}$')][string]$CommitSha,
    [string]$ProjectRoot = (Split-Path -Parent $PSScriptRoot)
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$release = & (Join-Path $PSScriptRoot 'release_metadata.ps1') -Tag $Tag -ArtifactsDirectory $ArtifactsDirectory -ProjectRoot $ProjectRoot
if ([string]::IsNullOrWhiteSpace($env:GH_TOKEN)) { throw 'GH_TOKEN is required to publish a release.' }

function Assert-ReleaseCommit {
    $remoteCommit = & gh api "repos/$Repository/commits/$Tag" --jq .sha
    if ($LASTEXITCODE -ne 0) { throw 'Resolving the remote release tag failed.' }
    if (($remoteCommit | Out-String).Trim() -ine $CommitSha) {
        throw 'Release tag no longer matches the tested commit; no release will be published.'
    }
}

Assert-ReleaseCommit
$query = '.[] | select(.tag_name == "' + $Tag + '") | {isDraft: .draft, url: .html_url}'
$existing = & gh api "repos/$Repository/releases" --paginate --jq $query
if ($LASTEXITCODE -ne 0) { throw 'Reading existing releases failed.' }
$states = @(
    foreach ($entry in @($existing)) {
        if ($null -eq $entry) { continue }
        foreach ($line in ([string]$entry -split '\r?\n')) {
            $trimmed = $line.Trim()
            if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
            $parsed = $trimmed | ConvertFrom-Json
            foreach ($item in @($parsed)) {
                if ($null -ne $item) { $item }
            }
        }
    }
)
if ($states.Count -gt 0) {
    $published = @($states | Where-Object { -not $_.isDraft })
    if ($published.Count -gt 0) {
        Write-Host "Release already published; keeping existing downloads: $($published[0].url)"
        return
    }
    if ($states.Count -gt 1) {
        $urls = @($states | ForEach-Object { $_.url }) -join ', '
        throw "Multiple draft releases exist for $Tag ($urls); remove duplicate drafts before publishing."
    }
}
else {
    $notesFile = [IO.Path]::GetTempFileName()
    try {
        [IO.File]::WriteAllText($notesFile, $release.ReleaseNotes + [char]10)
        & gh release create $Tag --repo $Repository --draft --verify-tag --title "CAD2NC $($release.Version)" --notes-file $notesFile
        if ($LASTEXITCODE -ne 0) { throw 'Creating the draft release failed.' }
    }
    finally { Remove-Item -LiteralPath $notesFile }
}

# Only drafts are changed. A failed upload leaves a resumable draft, never a
# published release with an incomplete set of downloads.
& gh release upload $Tag @($release.Assets) --repo $Repository --clobber
if ($LASTEXITCODE -ne 0) { throw 'Uploading release assets failed; the release remains a draft.' }
Assert-ReleaseCommit
& gh release edit $Tag --repo $Repository --draft=false
if ($LASTEXITCODE -ne 0) { throw 'Publishing the completed draft release failed.' }
