# Hosted evaluation only: immutable public Astral CPython, no installer/fallback.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:RUNNER_ARCH -cne 'X64' -or
    $env:GITHUB_REPOSITORY -cne 'jerryjwres-hue/picotoopet-v2.0' -or
    $env:GITHUB_REF -cnotin @('refs/heads/validation/windows-core-direct-gui-eval-20261226', 'refs/heads/validation/windows-core-terminal-proof-eval-20261226', 'refs/heads/validation/windows-core-terminal-proof-eval-20261226-r2', 'refs/heads/validation/windows-core-terminal-proof-eval-20261226-r3', 'refs/heads/validation/windows-core-terminal-proof-eval-20261226-r4', 'refs/heads/validation/windows-core-terminal-proof-eval-20261226-r5', 'refs/heads/validation/windows-core-terminal-proof-eval-20261226-r6', 'refs/heads/validation/windows-core-terminal-proof-eval-20261226-r7', 'refs/heads/validation/windows-core-terminal-proof-eval-20261226-r8', 'refs/heads/validation/windows-core-terminal-proof-eval-20261226-r9') -or
    $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or $env:GITHUB_RUN_ATTEMPT -cne '1' -or
    $env:GITHUB_SHA -cne $env:GITHUB_WORKFLOW_SHA -or $env:GITHUB_SHA -cnotmatch '^[a-f0-9]{40}$') {
    throw 'WINDOWS_CORE_PINNED_PYTHON_HOSTED_ONLY'
}

# Official immutable release metadata: asset ID 416919182, non-stripped
# install_only, Windows x64, CPython 3.12.13. This is Astral's build,
# not a python.org installer or actions/setup-python distribution.
$name = 'cpython-3.12.13+20260510-x86_64-pc-windows-msvc-install_only.tar.gz'
$url = [Uri]'https://github.com/astral-sh/python-build-standalone/releases/download/20260510/cpython-3.12.13%2B20260510-x86_64-pc-windows-msvc-install_only.tar.gz'
$expectedBytes = 45962574L
$expectedSha = '346dfbcb95171dd6d1275e6f8cb2e656cc15cb054c399ae54db57bfad4b1a60f'
$runner = Get-Item -LiteralPath $env:RUNNER_TEMP
if (-not $runner.PSIsContainer -or
    ($runner.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'WINDOWS_CORE_PYTHON_TEMP_NOT_ORDINARY'
}
$root = Join-Path $runner.FullName ('core-python-' + [Guid]::NewGuid().ToString('N'))
if (Test-Path -LiteralPath $root) { throw 'WINDOWS_CORE_PYTHON_ROOT_EXISTS' }
[void][IO.Directory]::CreateDirectory($root)
$archive = Join-Path $root $name

# No ambient proxy, automatic credential use, or unbounded redirect. The
# public fixed release redirects to GitHub's asset hosts. Do not log signed URLs.
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$handler.UseProxy = $false
$handler.UseDefaultCredentials = $false
$handler.UseCookies = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(180)
$cancel = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(180))
$response = $null
try {
    for ($hop = 0; $hop -le 3; $hop++) {
        if ($url.Scheme -cne 'https' -or $url.Port -ne 443 -or
            $url.Host -cnotin @('github.com', 'release-assets.githubusercontent.com',
                                'objects.githubusercontent.com') -or
            -not [string]::IsNullOrEmpty($url.UserInfo)) {
            throw 'WINDOWS_CORE_PYTHON_ASSET_REDIRECT'
        }
        $response = $client.GetAsync(
            $url, [Net.Http.HttpCompletionOption]::ResponseHeadersRead,
            $cancel.Token).GetAwaiter().GetResult()
        $status = [int]$response.StatusCode
        if ($status -eq 200) { break }
        if ($status -notin @(301, 302, 303, 307, 308) -or $hop -eq 3 -or
            $null -eq $response.Headers.Location) { throw 'WINDOWS_CORE_PYTHON_ASSET_STATUS' }
        $url = [Uri]::new($url, $response.Headers.Location)
        $response.Dispose()
        $response = $null
    }
    if ($null -eq $response -or [int]$response.StatusCode -ne 200) {
        throw 'WINDOWS_CORE_PYTHON_ASSET_MISSING'
    }
    if ($null -ne $response.Content.Headers.ContentLength -and
        $response.Content.Headers.ContentLength -ne $expectedBytes) {
        throw 'WINDOWS_CORE_PYTHON_ASSET_LENGTH'
    }
    $stream = $response.Content.ReadAsStreamAsync($cancel.Token).GetAwaiter().GetResult()
    try {
        $out = [IO.File]::Open($archive, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write,
                               [IO.FileShare]::None)
        try {
            $buffer = [byte[]]::new(65536)
            $total = 0L
            while (($read = $stream.ReadAsync(
                    $buffer, 0, $buffer.Length, $cancel.Token).GetAwaiter().GetResult()) -gt 0) {
                $total += $read
                if ($total -gt $expectedBytes) { throw 'WINDOWS_CORE_PYTHON_ASSET_LIMIT' }
                $out.Write($buffer, 0, $read)
            }
            if ($total -ne $expectedBytes) { throw 'WINDOWS_CORE_PYTHON_ASSET_TRUNCATED' }
        } finally { $out.Dispose() }
    } finally { $stream.Dispose() }
} finally {
    if ($null -ne $response) { $response.Dispose() }
    $cancel.Dispose()
    $client.Dispose()
}

# Extract only the digest-verified archive into our new ordinary directory.
# Do not call a general archive extractor. No links, special entries,
# alternate streams, path aliases, outside paths, or overwritten files.
$seen = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
$explicit = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$rootPrefix = [IO.Path]::GetFullPath($root) + [IO.Path]::DirectorySeparatorChar
function Join-SafeMember([string]$relative, [bool]$directory) {
    $parts = $relative.Split('/')
    if ($parts.Count -lt 1 -or ($parts.Count -eq 1 -and -not $directory) -or $parts[0] -cne 'python' -or $relative.Length -gt 1024) {
        throw 'WINDOWS_CORE_PYTHON_MEMBER_ROOT'
    }
    for ($i = 0; $i -lt $parts.Count; $i++) {
        $part = $parts[$i]
        if ([string]::IsNullOrEmpty($part) -or $part -in @('.', '..') -or $part.Length -gt 255 -or
            $part -match '[\x00-\x1F<>:"\\|?*]' -or $part -match '[. ]$' -or
            $part -match '^(?i:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9\u00B9\u00B2\u00B3]|LPT[1-9\u00B9\u00B2\u00B3])(?:\.|$)') {
            throw 'WINDOWS_CORE_PYTHON_MEMBER_NAME'
        }
        $prefix = $parts[0..$i] -join '/'
        $isDirectory = $i -lt $parts.Count - 1 -or $directory
        $kind = if ($isDirectory) { 'D:' } else { 'F:' }
        $description = $kind + $prefix
        $path = [IO.Path]::GetFullPath((Join-Path $root ($prefix.Replace('/', '\'))))
        if (-not $path.StartsWith($rootPrefix, [StringComparison]::Ordinal)) {
            throw 'WINDOWS_CORE_PYTHON_MEMBER_ESCAPE'
        }
        if ($seen.ContainsKey($prefix)) {
            if ($seen[$prefix] -cne $description -or -not $isDirectory) {
                throw 'WINDOWS_CORE_PYTHON_MEMBER_ALIAS'
            }
        } else {
            if ($seen.Count -ge 50000 -or (Test-Path -LiteralPath $path)) {
                throw 'WINDOWS_CORE_PYTHON_MEMBER_COLLISION_OR_LIMIT'
            }
            $seen.Add($prefix, $description)
            if ($isDirectory) { [void][IO.Directory]::CreateDirectory($path) }
        }
        if ($isDirectory) {
            $item = Get-Item -LiteralPath $path
            if (-not $item.PSIsContainer -or
                ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'WINDOWS_CORE_PYTHON_MEMBER_REPARSE'
            }
        }
    }
    return $path
}
$compressed = [IO.File]::Open($archive, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try {
    # Verify and rewind the same held read-only archive, with no write/delete sharing.
    if ($compressed.Length -ne $expectedBytes -or
        [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($compressed)).ToLowerInvariant() -cne $expectedSha) {
        throw 'WINDOWS_CORE_PYTHON_ARCHIVE_DIGEST'
    }
    $compressed.Position = 0
    $gzip = [IO.Compression.GZipStream]::new($compressed, [IO.Compression.CompressionMode]::Decompress)
    try {
        $tar = [System.Formats.Tar.TarReader]::new($gzip)
        try {
            $members = 0
            $expanded = 0L
            while ($null -ne ($entry = $tar.GetNextEntry())) {
                $members++
                if ($members -gt 50000) { throw 'WINDOWS_CORE_PYTHON_ENTRY_LIMIT' }
                $directory = $entry.EntryType -eq [System.Formats.Tar.TarEntryType]::Directory
                if (-not $directory -and $entry.EntryType -notin @(
                    [System.Formats.Tar.TarEntryType]::RegularFile,
                    [System.Formats.Tar.TarEntryType]::V7RegularFile)) {
                    throw 'WINDOWS_CORE_PYTHON_SPECIAL_ENTRY'
                }
                $relative = if ($directory -and $entry.Name.EndsWith('/')) { $entry.Name.Substring(0, $entry.Name.Length - 1) } else { $entry.Name }
                if (-not $explicit.Add($relative)) { throw 'WINDOWS_CORE_PYTHON_DUPLICATE_ENTRY' }
                $target = Join-SafeMember $relative $directory
                if ($directory) {
                    if ($entry.Length -ne 0) { throw 'WINDOWS_CORE_PYTHON_DIRECTORY_DATA' }
                    continue
                }
                if ($entry.Length -lt 0 -or $entry.Length -gt 268435456L -or
                    $expanded + $entry.Length -gt 1073741824L) {
                    throw 'WINDOWS_CORE_PYTHON_EXPANDED_LIMIT'
                }
                $expanded += $entry.Length
                $file = [IO.File]::Open($target, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write,
                                        [IO.FileShare]::None)
                try {
                    if ($entry.Length -gt 0) {
                        $remaining = $entry.Length
                        while ($remaining -gt 0) {
                            $count = $entry.DataStream.Read(
                                $buffer, 0, [int][Math]::Min($buffer.Length, $remaining))
                            if ($count -le 0) { throw 'WINDOWS_CORE_PYTHON_ENTRY_TRUNCATED' }
                            $file.Write($buffer, 0, $count)
                            $remaining -= $count
                        }
                        if ($entry.DataStream.ReadByte() -ne -1) {
                            throw 'WINDOWS_CORE_PYTHON_ENTRY_LENGTH'
                        }
                    }
                    if ($file.Length -ne $entry.Length) { throw 'WINDOWS_CORE_PYTHON_ENTRY_LENGTH' }
                } finally { $file.Dispose() }
            }
            if ($members -eq 0 -or $expanded -eq 0) { throw 'WINDOWS_CORE_PYTHON_EMPTY_ARCHIVE' }
        } finally { $tar.Dispose() }
    } finally { $gzip.Dispose() }
} finally { $compressed.Dispose() }

$python = Join-Path $root 'python\python.exe'
$item = Get-Item -LiteralPath $python
if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
    throw 'WINDOWS_CORE_PYTHON_IMAGE_NOT_ORDINARY'
}
# Absolute verified interpreter only. No PATH registration or fallback.
& $python -I -S -B -c "import sys,struct,platform; assert sys.version_info[:3]==(3,12,13) and sys.platform=='win32' and struct.calcsize('P')==8 and platform.python_implementation()=='CPython' and platform.machine().lower() in ('amd64','x86_64')"
if ($LASTEXITCODE -ne 0) { throw 'WINDOWS_CORE_PYTHON_VERSION_OR_ARCH' }
Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "python_path=$python" -Encoding utf8
Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "python_root=$root" -Encoding utf8
Add-Content -LiteralPath $env:GITHUB_OUTPUT -Value "python_archive=$archive" -Encoding utf8
Write-Output "WINDOWS_CORE_PINNED_PYTHON=PASS; ASTRAL_20260510; CPYTHON_3.12.13_X64; SHA256=$expectedSha"
