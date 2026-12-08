# Import only the pinned library and its license/readme. Normal builds never fetch GitHub.
param([string]$Checkout, [switch]$VerifyOnly)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$pin = Get-Content -Raw -LiteralPath (Join-Path $root 'vendor/FuFuReFS.lock.json') | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($Checkout)) {
    $candidates = @((Join-Path $root '../FuFuReFS'), (Join-Path $root 'reference/FuFuReFS')) |
        Where-Object { Test-Path -LiteralPath $_ }
    foreach ($candidate in $candidates) {
        git -C $candidate cat-file -e "$($pin.commit)^{commit}" 2>$null
        if ($LASTEXITCODE -eq 0) { $Checkout = $candidate; break }
    }
    if ([string]::IsNullOrWhiteSpace($Checkout)) {
        $Checkout = if ($candidates.Count -gt 0) { $candidates[0] } else { Join-Path $root '../FuFuReFS' }
    }
}
$checkout = (Resolve-Path -LiteralPath $Checkout).Path
if ($pin.commit -cnotmatch '^[0-9a-f]{40}$') { throw 'Pin a full commit in vendor/FuFuReFS.lock.json.' }
$origin = git -C $checkout remote get-url origin
if ($LASTEXITCODE -or (($origin -replace '^git@github.com:', 'https://github.com/') -replace '(\.git)?/$|\.git$','') -ne ($pin.repository -replace '\.git$','')) { throw 'Wrong upstream checkout.' }
$base = Join-Path $root 'vendor/FuFuReFS'
$entries = @(git -C $checkout ls-tree -r $pin.commit -- .gitattributes LICENSE README.md src/FuFuReFS)
if ($LASTEXITCODE -or !$entries.Count) { throw 'Pinned source revision unavailable.' }
$files = @{}
foreach ($e in $entries) {
    if ($e -cnotmatch '^100644 blob ([0-9a-f]{40})\t(\.gitattributes|LICENSE|README\.md|src/FuFuReFS/[A-Za-z0-9.]+\.(cs|csproj))$') { throw "Unexpected upstream entry: $e" }
    $files[$Matches[2]] = $Matches[1]
}
if (!$files.ContainsKey('src/FuFuReFS/FuFuReFS.csproj') -or !$files.ContainsKey('LICENSE') -or !$files.ContainsKey('README.md')) { throw 'Incomplete upstream tree.' }
# Never delete local changes or silently keep files removed upstream.
if (Test-Path -LiteralPath $base) {
    foreach ($f in Get-ChildItem -LiteralPath $base -File -Recurse -Force | Where-Object { $_.FullName -notmatch '[/\\](bin|obj)[/\\]' }) {
        if (!$files.ContainsKey([IO.Path]::GetRelativePath($base,$f.FullName).Replace('\','/'))) { throw "Unrecognized vendored file: $($f.FullName)" }
    }
    if (!$VerifyOnly -and (git -C $root status --porcelain -- vendor/FuFuReFS)) { throw 'Vendored sources have local changes.' }
}
if (!$VerifyOnly) {
    $tmp = [IO.Directory]::CreateDirectory((Join-Path $root 'tmp')).FullName
    $zip = Join-Path $tmp ('fufurefs-import-' + [guid]::NewGuid().ToString('N') + '.zip')
    try {
        git -C $checkout archive --format=zip --output=$zip $pin.commit -- .gitattributes LICENSE README.md src/FuFuReFS
        if ($LASTEXITCODE) { throw 'Could not archive pinned sources.' }
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            foreach ($path in $files.Keys) {
                $dest = Join-Path $base $path
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
                [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($path), $dest, $true)
            }
        } finally { $archive.Dispose() }
    } finally { [IO.File]::Delete($zip) }
}
foreach ($path in $files.Keys) {
    $local = "vendor/FuFuReFS/$path"
    if (!(Test-Path -LiteralPath (Join-Path $root $local)) -or (git -C $root hash-object --path=$local -- $local) -cne $files[$path]) { throw "Upstream mismatch: $path" }
}
Write-Output "Verified $($files.Count) upstream blobs at $($pin.commit)"
