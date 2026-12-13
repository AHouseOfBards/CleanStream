<#
  Builds a CleanStream release and publishes it to the beta channel.

    .\build.ps1 -Version 0.3.0.0 -Changelog "..."              # build + zip only
    .\build.ps1 -Version 0.3.0.0 -Changelog "..." -Publish     # also release it on the beta channel

  Steps: compile against the lowest 12.x Jellyfin package (one build for every 12.x server), zip the plugin DLL and
  MD5 it. With -Publish: create GitHub pre-release v<Version> with the zip, then add the version to manifest.json on
  the beta branch (newest first) and push that branch. main never holds a manifest (Coordination #60): servers read
  the beta channel from https://raw.githubusercontent.com/AHouseOfBards/CleanStream/beta/manifest.json, and stable
  versions go to the Campground catalog.
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$Changelog,
    [switch]$Publish
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$dotnet = 'C:\Program Files\dotnet\dotnet.exe'
$gh = 'C:\Program Files\GitHub CLI\gh.exe'
$git = 'C:\Program Files\Git\cmd\git.exe'
$repo = 'AHouseOfBards/CleanStream'
$targetAbi = '12.0.0.0'
$guid = '575fdaea-52dd-4363-a84b-69c5c52daded'

$out = Join-Path $PSScriptRoot "artifacts\$Version"
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
& $dotnet publish Jellyfin.Plugin.CleanStream -c Release -o "$out\publish" "-p:Version=$Version" -nologo
if ($LASTEXITCODE) { throw "build failed" }

$zip = Join-Path $out "cleanstream_$Version.zip"
Compress-Archive -Path "$out\publish\Jellyfin.Plugin.CleanStream.dll" -DestinationPath $zip -Force
$md5 = (Get-FileHash $zip -Algorithm MD5).Hash.ToLower()
"zip: $zip  md5: $md5"

if (-not $Publish) { return }

# git and gh write progress to stderr, and Windows PowerShell turns that into a terminating error under 'Stop' (the
# first run died on "couldn't find remote ref beta"). From here every native call is checked by its exit code.
$ErrorActionPreference = 'Continue'

# The beta branch in its own worktree, so the working copy on main is never touched.
$tree = Join-Path $PSScriptRoot 'artifacts\beta-branch'
if (Test-Path $tree) { & $git worktree remove --force $tree; Remove-Item $tree -Recurse -Force -ErrorAction SilentlyContinue }
& $git worktree prune
& $git ls-remote --exit-code --heads origin beta | Out-Null
if ($LASTEXITCODE -eq 0) {
    & $git fetch origin beta
    if ($LASTEXITCODE) { throw "couldn't fetch the beta branch" }
    & $git worktree add -B beta $tree origin/beta
} else {
    # First release on this channel: a branch holding only the manifest. A failed earlier run may have left a local
    # beta branch that never reached GitHub; it's dropped, since --orphan -B won't reset an existing branch.
    & $git show-ref --verify --quiet refs/heads/beta
    if ($LASTEXITCODE -eq 0) { & $git branch -D beta }
    & $git worktree add --orphan -b beta $tree
}
if ($LASTEXITCODE) { throw "couldn't open the beta branch" }

$manifestPath = Join-Path $tree 'manifest.json'
if (Test-Path $manifestPath) {
    # Windows PowerShell returns a JSON array as one object; ForEach-Object unrolls it into its entries.
    $manifest = @((Get-Content $manifestPath -Raw | ConvertFrom-Json) | ForEach-Object { $_ })
} else {
    $manifest = @([pscustomobject]@{
        category    = 'General'
        guid        = $guid
        name        = 'CleanStream'
        description = 'Playback for Jellyfin. Starts fast, plays the original file when the connection allows it, and changes quality smoothly when it doesn''t. Beta: watches and diagnoses playback, and changes nothing yet.'
        overview    = 'Playback for Jellyfin (beta).'
        owner       = 'AHouseOfBards'
        imageUrl    = 'https://raw.githubusercontent.com/AHouseOfBards/Campground-Jellyfin/main/images/cleanstream.png'
        versions    = @()
    })
}
$plugin = $manifest | Where-Object guid -eq $guid
$entry = [pscustomobject]@{
    version   = $Version
    changelog = $Changelog
    targetAbi = $targetAbi
    sourceUrl = "https://github.com/$repo/releases/download/v$Version/cleanstream_$Version.zip"
    checksum  = $md5
    timestamp = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
}
$plugin.versions = @($entry) + @($plugin.versions | Where-Object version -ne $Version)
$json = ConvertTo-Json -InputObject @($manifest) -Depth 6
$null = $json | ConvertFrom-Json  # a manifest that doesn't parse never leaves this machine
[IO.File]::WriteAllText($manifestPath, $json, (New-Object Text.UTF8Encoding $false))
"manifest.json updated ($(@($plugin.versions).Count) version(s))"

& $gh release view "v$Version" --repo $repo *> $null
if ($LASTEXITCODE -eq 0) {
    # A re-run after a failed push: replace the zip so it matches the checksum just written.
    & $gh release upload "v$Version" $zip --repo $repo --clobber
} else {
    # Notes from a file: Windows PowerShell mangles double quotes in native arguments, and 0.4.1.0's changelog
    # ("Also on TV apps") made gh fail.
    $notes = Join-Path $out 'notes.md'
    [IO.File]::WriteAllText($notes, $Changelog, (New-Object Text.UTF8Encoding $false))
    & $gh release create "v$Version" $zip --repo $repo --title "CleanStream $Version" --notes-file $notes --prerelease
}
if ($LASTEXITCODE) { throw "release failed" }

# The pre-push hook runs tools/guard-public.sh from the branch being pushed, with that branch's settings. Without a
# copy here it can't run (the first publish failed on exactly that), and without the conf it would skip the IP check.
$null = New-Item -ItemType Directory -Force (Join-Path $tree 'tools')
Copy-Item tools\guard-public.sh, tools\guard-public.conf (Join-Path $tree 'tools') -Force
& $git -C $tree add manifest.json tools/guard-public.sh tools/guard-public.conf
& $git -C $tree diff --cached --quiet
if ($LASTEXITCODE) {
    & $git -C $tree commit -m "Beta $Version" -m "Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>"
    if ($LASTEXITCODE) { throw "commit failed" }
    & $git -C $tree push -u origin beta
    if ($LASTEXITCODE) { throw "push failed" }
} else {
    'manifest.json unchanged; nothing to commit'
}
& $git worktree remove --force $tree
"Published. Servers on the beta channel get it from https://raw.githubusercontent.com/$repo/beta/manifest.json"
