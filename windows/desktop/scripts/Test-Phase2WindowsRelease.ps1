# Phase 2 Windows 预编译发布包门禁；必须在原生 Windows runner 上通过。
[CmdletBinding()]
param(
    [string]$ReleaseRoot = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ProgressPreference    = "SilentlyContinue"

function ConvertTo-NativeArgument {
    param([Parameter(Mandatory)][string]$Value)

    if ($Value -notmatch '[\s"]') { return $Value }
    return '"' + ($Value -replace '"', '\\"') + '"'
}

function Read-JsonUtf8 {
    param([Parameter(Mandatory)][string]$Path)

    $encoding = [System.Text.UTF8Encoding]::new($false, $true)
    $json = [System.IO.File]::ReadAllText($Path, $encoding)
    return ($json | ConvertFrom-Json)
}

function Write-JsonUtf8 {
    param(
        [Parameter(Mandatory)]$Value,
        [Parameter(Mandatory)][string]$Path
    )

    $encoding = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText(
        $Path,
        ($Value | ConvertTo-Json -Depth 30),
        $encoding)
}

function Write-Utf8NoBom {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Value)

    [System.IO.File]::WriteAllText(
        $Path,
        $Value,
        [System.Text.UTF8Encoding]::new($false))
}

function Invoke-CheckedProcess {
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [int[]]$ExpectedExitCodes = @(0),
        [int]$TimeoutSeconds = 120
    )

    $argumentLine = ($Arguments | ForEach-Object {
        ConvertTo-NativeArgument -Value $_
    }) -join ' '
    $startInfo                        = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName               = $FilePath
    $startInfo.Arguments              = $argumentLine
    $startInfo.UseShellExecute        = $false
    $startInfo.CreateNoWindow         = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError  = $true

    $process           = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    try {
        if (-not $process.Start()) {
            throw "无法启动进程：$FilePath"
        }
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            try { $process.Kill() } catch { }
            try { $process.WaitForExit() } catch { }
            throw "进程自检超时：$FilePath"
        }
        $process.WaitForExit()
        $process.Refresh()
        $stdout   = $stdoutTask.GetAwaiter().GetResult()
        $stderr   = $stderrTask.GetAwaiter().GetResult()
        $exitCode = [int]$process.ExitCode
        if (-not [string]::IsNullOrWhiteSpace($stdout)) {
            Write-Host $stdout.TrimEnd()
        }
        if (-not [string]::IsNullOrWhiteSpace($stderr)) {
            Write-Host $stderr.TrimEnd()
        }
        if ($ExpectedExitCodes -notcontains $exitCode) {
            throw "进程退出码不符合预期（实际 $exitCode，预期 $($ExpectedExitCodes -join ',')）：$FilePath"
        }
        return [pscustomobject][ordered]@{
            ExitCode = $exitCode
            StdOut   = $stdout
            StdErr   = $stderr
        }
    }
    finally {
        $process.Dispose()
    }
}

function Invoke-ReleaseScript {
    param(
        [Parameter(Mandatory)][string]$ScriptPath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [int[]]$ExpectedExitCodes = @(0),
        [int]$TimeoutSeconds = 180
    )

    $powershell = Join-Path $env:SystemRoot "System32\WindowsPowerShell\v1.0\powershell.exe"
    $nativeArguments = @(
        "-NoLogo",
        "-NoProfile",
        "-NonInteractive",
        "-ExecutionPolicy", "Bypass",
        "-File", $ScriptPath
    ) + $Arguments
    return Invoke-CheckedProcess `
        -FilePath $powershell `
        -Arguments $nativeArguments `
        -ExpectedExitCodes $ExpectedExitCodes `
        -TimeoutSeconds $TimeoutSeconds
}

function Assert-ManifestFiles {
    param(
        [Parameter(Mandatory)]$Manifest,
        [Parameter(Mandatory)][string]$PayloadRoot
    )

    foreach ($entry in $Manifest.files) {
        $relative = [string]$entry.path
        if ([string]::IsNullOrWhiteSpace($relative) -or
            $relative.Contains("..") -or
            [System.IO.Path]::IsPathRooted($relative)) {
            throw "发布清单包含非法相对路径：$relative"
        }
        $path = Join-Path $PayloadRoot ($relative -replace '/', [System.IO.Path]::DirectorySeparatorChar)
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "发布文件缺失：$relative"
        }
        $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne [string]$entry.sha256) {
            throw "发布文件哈希不一致：$relative"
        }
        if ((Get-Item -LiteralPath $path).Length -ne [long]$entry.size_bytes) {
            throw "发布文件大小不一致：$relative"
        }
    }
}

function Assert-PowerShellSyntax {
    param([Parameter(Mandatory)][string]$Path)

    $tokens = $null
    $errors = $null
    [System.Management.Automation.Language.Parser]::ParseFile(
        $Path,
        [ref]$tokens,
        [ref]$errors) | Out-Null
    if ($errors.Count -gt 0) {
        $messages = ($errors | ForEach-Object { $_.Message }) -join ' | '
        throw "PowerShell 语法失败：$Path | $messages"
    }
}

function Copy-PackageRoot {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination
    )

    if (Test-Path -LiteralPath $Destination) {
        Remove-Item -LiteralPath $Destination -Recurse -Force
    }
    Copy-Item -LiteralPath $Source -Destination $Destination -Recurse -Force
    return $Destination
}

function Update-ManifestFileEntry {
    param(
        [Parameter(Mandatory)]$Manifest,
        [Parameter(Mandatory)][string]$PackageRoot,
        [Parameter(Mandatory)][string]$RelativePath
    )

    $path = Join-Path $PackageRoot ("payload\" + ($RelativePath -replace '/', '\'))
    $entry = $Manifest.files | Where-Object {
        [string]$_.path -eq $RelativePath
    } | Select-Object -First 1
    if ($null -eq $entry) {
        throw "夹具清单缺少文件：$RelativePath"
    }
    $entry.sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    $entry.size_bytes = (Get-Item -LiteralPath $path).Length
}

function Set-PackageVersion {
    param(
        [Parameter(Mandatory)][string]$PackageRoot,
        [Parameter(Mandatory)][string]$Version
    )

    $manifestPath = Join-Path $PackageRoot "release-manifest.json"
    $manifest = Read-JsonUtf8 -Path $manifestPath
    $manifest.version = $Version
    Write-JsonUtf8 -Value $manifest -Path $manifestPath
    return $manifest
}

function Set-PackageProductVersion {
    param(
        [Parameter(Mandatory)][string]$PackageRoot,
        [Parameter(Mandatory)][string]$ProductVersion
    )

    if ($ProductVersion -notmatch '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$') {
        throw "夹具产品版本必须是四段数字：$ProductVersion"
    }
    $manifestPath = Join-Path $PackageRoot "release-manifest.json"
    $manifest = Read-JsonUtf8 -Path $manifestPath
    $manifest.product_version = $ProductVersion
    $versionFile = Join-Path $PackageRoot "payload\product-version.txt"
    Write-Utf8NoBom -Path $versionFile -Value "$ProductVersion`n"
    Update-ManifestFileEntry `
        -Manifest $manifest `
        -PackageRoot $PackageRoot `
        -RelativePath "product-version.txt"
    Write-JsonUtf8 -Value $manifest -Path $manifestPath
    return $manifest
}

function Set-FastExitApplication {
    param(
        [Parameter(Mandatory)][string]$PackageRoot,
        [Parameter(Mandatory)][string]$Version
    )

    $manifest = Set-PackageVersion -PackageRoot $PackageRoot -Version $Version
    $fastExit = Join-Path $env:SystemRoot "System32\whoami.exe"
    if (-not (Test-Path -LiteralPath $fastExit -PathType Leaf)) {
        throw "找不到激活失败夹具程序：$fastExit"
    }
    $appPath = Join-Path $PackageRoot "payload\Picotoo Pet AI.exe"
    Copy-Item -LiteralPath $fastExit -Destination $appPath -Force
    Update-ManifestFileEntry `
        -Manifest $manifest `
        -PackageRoot $PackageRoot `
        -RelativePath "Picotoo Pet AI.exe"
    Write-JsonUtf8 -Value $manifest -Path (Join-Path $PackageRoot "release-manifest.json")
}

function Get-LatestReport {
    param(
        [Parameter(Mandatory)][string]$DataRoot,
        [Parameter(Mandatory)][string]$Filter
    )

    $reportsRoot = Join-Path $DataRoot "reports"
    $report = Get-ChildItem -LiteralPath $reportsRoot -Filter $Filter -File |
        Sort-Object LastWriteTimeUtc -Descending |
        Select-Object -First 1
    if ($null -eq $report) {
        throw "未找到夹具报告：$Filter"
    }
    return $report
}

function Copy-ValidatedReport {
    param(
        [Parameter(Mandatory)][string]$DataRoot,
        [Parameter(Mandatory)][string]$Filter,
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$ExpectedStatus
    )

    $reportFile = Get-LatestReport -DataRoot $DataRoot -Filter $Filter
    $report = Read-JsonUtf8 -Path $reportFile.FullName
    if ([string]$report.status -ne $ExpectedStatus) {
        throw "夹具报告状态错误：$($reportFile.Name) | $($report.status)"
    }
    Copy-Item -LiteralPath $reportFile.FullName -Destination $Destination -Force
    return $report
}

function Invoke-ExpectedRollbackRefusal {
    param(
        [Parameter(Mandatory)][string]$ScriptPath,
        [Parameter(Mandatory)][string]$DataRoot,
        [Parameter(Mandatory)][string]$DesktopDirectory,
        [Parameter(Mandatory)][string]$ExpectedReason,
        [Parameter(Mandatory)][string]$EvidencePath
    )

    # 原生回滚只将拒绝原因写入 JSON；不能用空 stdout 误判安全负例。
    $reportsRoot = Join-Path $DataRoot "reports"
    $before = @(Get-ChildItem -LiteralPath $reportsRoot -Filter "phase2-rollback-*.json" -File |
        ForEach-Object FullName)
    $currentPath = Join-Path $DataRoot "current_version.json"
    $previousPath = Join-Path $DataRoot "previous_version.json"
    $currentHash = (Get-FileHash -LiteralPath $currentPath -Algorithm SHA256).Hash
    $previousHash = (Get-FileHash -LiteralPath $previousPath -Algorithm SHA256).Hash
    $shortcuts = @(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory)
    $sshPath = Get-PicotooTunnelShortcutPath
    $sshHash = (Get-FileHash -LiteralPath $sshPath -Algorithm SHA256).Hash

    [void](Invoke-ReleaseScript -ScriptPath $ScriptPath -Arguments @(
        '-DataRoot', $DataRoot,
        '-DesktopDirectory', $DesktopDirectory,
        '-ActivationSelfTest', '-SuppressReportOpen'
    ) -ExpectedExitCodes @(1))

    # 只接受本次调用新生成的唯一报告；任何激活报告均证明负例失败。
    $fresh = @(Get-ChildItem -LiteralPath $reportsRoot -Filter "phase2-rollback-*.json" -File |
        Where-Object { $before -notcontains $_.FullName })
    if ($fresh.Count -ne 1 -or $fresh[0].Name -like 'phase2-rollback-activation-*') {
        throw 'P0_ROLLBACK_REFUSAL_REPORT_NOT_UNIQUE'
    }
    $denial = Read-JsonUtf8 -Path $fresh[0].FullName
    if ([string]$denial.status -ne 'fail' -or
        [string]$denial.error -cne $ExpectedReason -or
        $null -ne $denial.activation -or $null -ne $denial.recovery -or
        $null -ne $denial.current_after -or $null -ne $denial.previous_after) {
        throw "P0_ROLLBACK_REFUSAL_REASON_MISMATCH: expected=$ExpectedReason; actual=$($denial.error)"
    }

    # 拒绝发生后，两个版本指针和全部快捷方式必须保持原样。
    if ((Get-FileHash -LiteralPath $currentPath -Algorithm SHA256).Hash -ne $currentHash -or
        (Get-FileHash -LiteralPath $previousPath -Algorithm SHA256).Hash -ne $previousHash -or
        (Get-FileHash -LiteralPath $sshPath -Algorithm SHA256).Hash -ne $sshHash) {
        throw 'P0_ROLLBACK_REFUSAL_CHANGED_ACTIVATION_STATE'
    }
    Assert-ShortcutSnapshotEqual -Expected $shortcuts -Actual @(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory)
    Copy-Item -LiteralPath $fresh[0].FullName -Destination $EvidencePath -Force
    Write-Host "P0_ROLLBACK_REFUSAL=PASS; REASON=$ExpectedReason; ACTIVATION=0; POINTERS_UNCHANGED=YES"
}

function Assert-PointerVersions {
    param(
        [Parameter(Mandatory)][string]$DataRoot,
        [Parameter(Mandatory)][string]$CurrentVersion,
        [Parameter(Mandatory)][string]$PreviousVersion,
        [string]$CurrentProductVersion = "",
        [string]$PreviousProductVersion = ""
    )

    $current = Read-JsonUtf8 -Path (Join-Path $DataRoot "current_version.json")
    $previous = Read-JsonUtf8 -Path (Join-Path $DataRoot "previous_version.json")
    if ([string]$current.version -ne $CurrentVersion) {
        throw "current_version.json 版本错误：$($current.version)"
    }
    if ([string]$previous.version -ne $PreviousVersion) {
        throw "previous_version.json 版本错误：$($previous.version)"
    }
    if (-not [string]::IsNullOrWhiteSpace($CurrentProductVersion) -and
        [string]$current.product_version -ne $CurrentProductVersion) {
        throw "current_version.json 产品版本错误：$($current.product_version)"
    }
    if (-not [string]::IsNullOrWhiteSpace($PreviousProductVersion) -and
        [string]$previous.product_version -ne $PreviousProductVersion) {
        throw "previous_version.json 产品版本错误：$($previous.product_version)"
    }
    if (-not ($current.PSObject.Properties.Name -contains "shortcut_state") -or
        -not ($previous.PSObject.Properties.Name -contains "shortcut_state")) {
        throw "版本指针缺少 shortcut_state。"
    }
    return [pscustomobject][ordered]@{
        current  = $current
        previous = $previous
    }
}

function Convert-ShortcutSnapshotToJson {
    param([Parameter(Mandatory)]$ShortcutState)

    return (@($ShortcutState | Sort-Object location, name) |
        ConvertTo-Json -Depth 20 -Compress)
}

function Assert-ShortcutSnapshotEqual {
    param(
        [Parameter(Mandatory)]$Expected,
        [Parameter(Mandatory)]$Actual
    )

    $expectedJson = Convert-ShortcutSnapshotToJson -ShortcutState $Expected
    $actualJson = Convert-ShortcutSnapshotToJson -ShortcutState $Actual
    if ($expectedJson -ne $actualJson) {
        throw "快捷方式快照不一致。expected=$expectedJson actual=$actualJson"
    }
}

function Assert-VersionedShortcutNames {
    param(
        [Parameter(Mandatory)]$ShortcutState,
        [Parameter(Mandatory)][string]$ProductVersion
    )

    $expectedName = "Picotoo Pet AI $ProductVersion.lnk"
    $entries = @($ShortcutState)
    if ($entries.Count -ne 3) {
        throw "版本快捷方式数量不是 3：$($entries.Count)"
    }
    foreach ($entry in $entries) {
        if ([string]$entry.name -ne $expectedName) {
            throw "快捷方式名称错误：$($entry.name)"
        }
    }
}

function Set-CorruptDesktopShortcut {
    param(
        [Parameter(Mandatory)][string]$DesktopDirectory,
        [Parameter(Mandatory)][string]$ProductVersion
    )

    $path = Join-Path $DesktopDirectory "Picotoo Pet AI $ProductVersion.lnk"
    $shell = New-Object -ComObject WScript.Shell
    try {
        $shortcut = $shell.CreateShortcut($path)
        $shortcut.TargetPath = Join-Path $env:SystemRoot "System32\notepad.exe"
        $shortcut.Arguments = "/fixture-corrupt"
        $shortcut.WorkingDirectory = $env:SystemRoot
        $shortcut.Description = "fixture-corrupt"
        $shortcut.Save()
    }
    finally {
        if ($null -ne $shell -and [System.Runtime.InteropServices.Marshal]::IsComObject($shell)) {
            [void][System.Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
        }
    }
}

function Test-R7NativeFixture {
    param($DataRoot, $DesktopDirectory, $EvidenceRoot, $Name, $VersionA, $VersionB, $Manifest, $Verify, $Rollback)
    if ($env:GITHUB_REF -cnotin @('refs/heads/validation/r7-offline-editorial-player-20261224','refs/heads/validation/r8-offline-editorial-project-worklist-20261224','refs/heads/validation/r9-prepared-director-integrated-candidate-20261225')) { return }
    & (Join-Path $PSScriptRoot '..\..\..\scripts\ci\Assert-R7HostedCheckout.ps1')
    # The script minted exactly one GUID root for this run. Do not compare a DOS 8.3 alias with a provider spelling.
    if ($Name -cnotin @('normal','redirected-OneDrive') -or $VersionA -cne "fixture-$Name-a" -or $VersionB -cne "fixture-$Name-b") {
        throw 'R7_DISPOSABLE_FIXTURE_NAME_OR_VERSIONS_INVALID'
    }
    if (-not ('R7FixtureWitness' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot '..\..\..\scripts\ci\R7FixtureWitness.cs') -ErrorAction Stop
    }
    # Non-writing negative control: an existing real directory in the very same fixture is not the admitted data root.
    $wrong=$null; $wrongRejected=$false
    try { $wrong=[R7FixtureWitness]::Open($env:TEMP,$script:tempRoot,$DesktopDirectory,$Name,$VersionA) }
    catch { if ($_.Exception.GetBaseException().Message -cne 'R7_FIXTURE_CANONICAL_ROOT_MISMATCH: data') { throw }; $wrongRejected=$true }
    finally { if ($null -ne $wrong) { $wrong.Dispose() } }
    if (!$wrongRejected) { throw 'R7_DISPOSABLE_SIBLING_WAS_NOT_REFUSED' }
    $leaf='media-native/PicotooPet.LocalEditorialMedia.v1.dll'
    $entry=@($Manifest.files | Where-Object path -ceq $leaf)
    if($entry.Count -ne 1 -or [long]$entry[0].size_bytes -le 0 -or [long]$entry[0].size_bytes -gt 8MB) {
        throw 'R7_NATIVE_FIXTURE_MANIFEST_ABSENT'
    }
    foreach($v in @($VersionB,$VersionA)) {
        $held=[R7FixtureWitness]::Open($env:TEMP,$script:tempRoot,$DataRoot,$Name,$v)
        try {
        $p=$held.LeafPath
        $orig=[IO.File]::ReadAllBytes($p)
        if ($orig.Length -ne [long]$entry[0].size_bytes -or (Get-FileHash -LiteralPath $p).Hash -ne $entry[0].sha256) {
            throw 'R7_INSTALLED_NATIVE_NOT_IDENTICAL'
        }
        $change=[byte[]]$orig.Clone(); $change[-1]=$change[-1] -bxor 1
        try {
            [IO.File]::WriteAllBytes($p,$change)
            if ($v -ceq $VersionB) {
                [void](Invoke-ReleaseScript -ScriptPath $Verify -Arguments @('-DataRoot',$DataRoot,
                    '-DesktopDirectory',$DesktopDirectory,'-OfflinePackageOnly','-SuppressReportOpen') -ExpectedExitCodes @(2))
                $refusal=Copy-ValidatedReport -DataRoot $DataRoot -Filter 'phase2-windows-verification.json' `
                    -Destination (Join-Path $EvidenceRoot "$Name-r7-native-verify-refusal.json") -ExpectedStatus 'fail'
                if (@($refusal.errors).Count -ne 1 -or -not ([string]$refusal.errors[0]).EndsWith("当前版本 SHA-256 不一致：$leaf",[StringComparison]::Ordinal)) {
                    throw 'R7_BAD_NATIVE_VERIFY_NOT_REFUSED_FOR_EXACT_REASON'
                }
            } else {
                Invoke-ExpectedRollbackRefusal -ScriptPath $Rollback -DataRoot $DataRoot -DesktopDirectory $DesktopDirectory `
                    -ExpectedReason "回滚版本 SHA-256 不一致：$leaf" -EvidencePath (Join-Path $EvidenceRoot "$Name-r7-native-rollback-refusal.json")
            }
        } finally {
            [IO.File]::WriteAllBytes($p,$orig)
            if ((Get-FileHash -LiteralPath $p).Hash -ne $entry[0].sha256) { throw 'R7_DISPOSABLE_LEAF_RESTORE_FAILED' }
        }
        } finally { $held.Dispose() }
    }
    Write-Host "R7_ACTUAL_INSTALL_VERIFY_ROLLBACK_NATIVE_TAMPER_REJECTED=PASS; FIXTURE=$Name"
}

function Invoke-LifecycleFixture {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$DesktopDirectory,
        [Parameter(Mandatory)][string]$SourcePackageRoot,
        [Parameter(Mandatory)][string]$FixtureRoot,
        [Parameter(Mandatory)][string]$EvidenceRoot
    )

    $fixturePath = Join-Path $FixtureRoot $Name
    $dataRoot    = Join-Path $fixturePath "data"
    $appData     = Join-Path $fixturePath "AppData\Roaming"
    $localData   = Join-Path $fixturePath "AppData\Local"
    New-Item -ItemType Directory -Path $dataRoot, $appData, $localData, $DesktopDirectory -Force | Out-Null

    $originalAppData      = $env:APPDATA
    $originalLocalAppData = $env:LOCALAPPDATA
    try {
        $env:APPDATA      = $appData
        $env:LOCALAPPDATA = $localData

        $packageA = Copy-PackageRoot `
            -Source $SourcePackageRoot `
            -Destination (Join-Path $fixturePath "package-a")
        $packageB = Copy-PackageRoot `
            -Source $SourcePackageRoot `
            -Destination (Join-Path $fixturePath "package-b")
        $packageFailure = Copy-PackageRoot `
            -Source $SourcePackageRoot `
            -Destination (Join-Path $fixturePath "package-activation-failure")

        $versionA = "fixture-$Name-a"
        $versionB = "fixture-$Name-b"
        $versionFailure = "fixture-$Name-activation-failure"
        $productVersionA = "2.3.5.9"
        $productVersionB = "2.3.6.1"
        [void](Set-PackageVersion -PackageRoot $packageA -Version $versionA)
        [void](Set-PackageProductVersion -PackageRoot $packageA -ProductVersion $productVersionA)
        [void](Set-PackageVersion -PackageRoot $packageB -Version $versionB)
        [void](Set-PackageProductVersion -PackageRoot $packageB -ProductVersion $productVersionB)
        [void](Set-PackageProductVersion -PackageRoot $packageFailure -ProductVersion $productVersionB)
        Set-FastExitApplication -PackageRoot $packageFailure -Version $versionFailure

        $installerA       = Join-Path $packageA "Install-Phase2Prebuilt.ps1"
        $installerB       = Join-Path $packageB "Install-Phase2Prebuilt.ps1"
        $installerFailure = Join-Path $packageFailure "Install-Phase2Prebuilt.ps1"
        $verifierB        = Join-Path $packageB "Verify-Phase2Prebuilt.ps1"
        $rollbackB        = Join-Path $packageB "Rollback-Phase2Prebuilt.ps1"
        $commonB          = Join-Path $packageB "Phase2Prebuilt.Common.ps1"
        . $commonB

        # UiPreview-only fail-closed negative: a fresh isolated profile MUST reject install
        # before creating an installed version or activation shortcut.
        $fixtureManifest = Read-JsonUtf8 -Path (Join-Path $packageA 'release-manifest.json')
        if ([string]$fixtureManifest.validation_scope -eq 'windows-ui-preview') {
            $refusal = Invoke-ReleaseScript -ScriptPath $installerA -Arguments @(
                '-PackageRoot', $packageA,
                '-DataRoot', $dataRoot,
                '-DesktopDirectory', $DesktopDirectory,
                '-ActivationSelfTest',
                '-SuppressReportOpen'
            ) -ExpectedExitCodes @(1)
            if ($refusal.StdOut -notmatch 'P0_PREVIEW_HOLD_FIRST_REQUIRED') {
                throw 'P0_PREVIEW_UNARMED_REFUSAL_REASON_MISSING'
            }
            if (Test-Path -LiteralPath (Join-Path $dataRoot 'current_version.json')) {
                throw 'P0_PREVIEW_UNARMED_CHANGED_CURRENT_VERSION'
            }
            if (@(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory).Count -ne 0) {
                throw 'P0_PREVIEW_UNARMED_CREATED_ACTIVATION_SHORTCUT'
            }
            Write-Host 'P0_PREVIEW_UNARMED_INSTALL_REFUSED=PASS; ACTIVATION=0'

            # Test the actual packaged operator script in native Windows PowerShell 5.1
            # with this fixture's isolated LOCALAPPDATA before the normal install.
            $bootstrap = Join-Path $packageA 'Prepare-P0ThreeShotHold.ps1'
            if (-not (Test-Path -LiteralPath $bootstrap -PathType Leaf)) {
                throw 'P0_PREVIEW_FIXTURE_BOOTSTRAP_MISSING'
            }
            Assert-PowerShellSyntax -Path $bootstrap
            $prepared = Invoke-CheckedProcess `
                -FilePath (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') `
                -Arguments @('-NoLogo','-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$bootstrap)
            if ($prepared.StdOut -notmatch 'P0_HOLD_PREPARED=PASS; ARMED=PASS') {
                throw 'P0_PREVIEW_FIXTURE_HOLD_PREPARATION_FAILED'
            }
            $gate = Join-Path $localData 'PicotooPetV2\MediaWorker\v1\three-shot-acceptance.json'
            $marker = $gate + '.armed'
            if (-not (Test-Path -LiteralPath $gate -PathType Leaf) -or
                -not (Test-Path -LiteralPath $marker -PathType Leaf) -or
                [IO.File]::ReadAllBytes($marker).Length -lt 1) {
                throw 'P0_PREVIEW_FIXTURE_HOLD_NOT_DURABLE'
            }
            $state = Get-Content -LiteralPath $gate -Raw | ConvertFrom-Json
            if ($state.schema_version -ne '1.0' -or $state.mode -ne 'hold') {
                throw 'P0_PREVIEW_FIXTURE_HOLD_INVALID'
            }
            Write-Host 'P0_PREVIEW_FIXTURE_HOLD_FIRST=PASS; ARMED=PASS'
        }

        [void](Invoke-ReleaseScript -ScriptPath $installerA -Arguments @(
            "-PackageRoot", $packageA,
            "-DataRoot", $dataRoot,
            "-DesktopDirectory", $DesktopDirectory,
            "-ActivationSelfTest",
            "-SuppressReportOpen"
        ))
        $installA = Copy-ValidatedReport `
            -DataRoot $dataRoot `
            -Filter "phase2-prebuilt-install-*.json" `
            -Destination (Join-Path $EvidenceRoot "$Name-install-a.json") `
            -ExpectedStatus "pass"
        Assert-VersionedShortcutNames `
            -ShortcutState $installA.shortcut_state `
            -ProductVersion $productVersionA
        $snapshotA = @(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory)
        Assert-ShortcutSnapshotEqual -Expected $installA.shortcut_state -Actual $snapshotA
        if ([string]$fixtureManifest.validation_scope -eq 'windows-ui-preview') {
            [void](Assert-PicotooTunnelShortcut -VersionRoot (Join-Path (Join-Path $dataRoot "versions") $versionA))
        }

        [void](Invoke-ReleaseScript -ScriptPath $installerB -Arguments @(
            "-PackageRoot", $packageB,
            "-DataRoot", $dataRoot,
            "-DesktopDirectory", $DesktopDirectory,
            "-ActivationSelfTest",
            "-SuppressReportOpen"
        ))
        $installB = Copy-ValidatedReport `
            -DataRoot $dataRoot `
            -Filter "phase2-prebuilt-install-*.json" `
            -Destination (Join-Path $EvidenceRoot "$Name-install-b.json") `
            -ExpectedStatus "pass"
        Assert-VersionedShortcutNames `
            -ShortcutState $installB.shortcut_state `
            -ProductVersion $productVersionB
        $snapshotB = @(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory)
        Assert-ShortcutSnapshotEqual -Expected $installB.shortcut_state -Actual $snapshotB
        if ([string]$fixtureManifest.validation_scope -eq 'windows-ui-preview') {
            [void](Assert-PicotooTunnelShortcut -VersionRoot (Join-Path (Join-Path $dataRoot "versions") $versionB))
        }
        if (Test-Path -LiteralPath (Join-Path $DesktopDirectory "Picotoo Pet AI 2.3.5.9.lnk")) {
            throw "升级后仍保留旧版本快捷方式。"
        }
        if (-not (Test-Path -LiteralPath (Join-Path $DesktopDirectory "Picotoo Pet AI 2.3.6.1.lnk"))) {
            throw "升级后缺少当前版本快捷方式。"
        }
        [void](Assert-PointerVersions `
            -DataRoot $dataRoot `
            -CurrentVersion $versionB `
            -PreviousVersion $versionA `
            -CurrentProductVersion $productVersionB `
            -PreviousProductVersion $productVersionA)

        [void](Invoke-ReleaseScript -ScriptPath $verifierB -Arguments @(
            "-DataRoot", $dataRoot,
            "-DesktopDirectory", $DesktopDirectory,
            "-OfflinePackageOnly",
            "-SuppressReportOpen"
        ))
        $verification = Copy-ValidatedReport `
            -DataRoot $dataRoot `
            -Filter "phase2-windows-verification.json" `
            -Destination (Join-Path $EvidenceRoot "$Name-verify-b.json") `
            -ExpectedStatus "pass"
        if ([string]$verification.product_version -ne $productVersionB -or
            -not [bool]$verification.release_validation.shortcuts_verified) {
            throw "VERIFY 没有验证产品版本和三处快捷方式。"
        }

        if ([string]$fixtureManifest.validation_scope -eq 'windows-ui-preview') {
            # 版本化 SSH 快捷方式如指向篡改后的 VBS，真实离线 VERIFY 必须拒绝。
            $sshLink = Get-PicotooTunnelShortcutPath
            $shell = New-Object -ComObject WScript.Shell
            try {
                $shortcut = $shell.CreateShortcut($sshLink)
                $oldArgument = [string]$shortcut.Arguments
                $shortcut.Arguments = '"C:\\untrusted\\not-picotoo.vbs"'
                $shortcut.Save()
            }
            finally {
                if ([Runtime.InteropServices.Marshal]::IsComObject($shell)) {
                    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($shell)
                }
            }
            try {
                $refused = Invoke-ReleaseScript -ScriptPath $verifierB -Arguments @(
                    '-DataRoot', $dataRoot,
                    '-DesktopDirectory', $DesktopDirectory,
                    '-OfflinePackageOnly', '-SuppressReportOpen'
                ) -ExpectedExitCodes @(2)
                $refusalReport = Copy-ValidatedReport -DataRoot $dataRoot `
                    -Filter 'phase2-windows-verification.json' `
                    -Destination (Join-Path $EvidenceRoot "$Name-ssh-shortcut-tamper.json") `
                    -ExpectedStatus 'fail'
                if (($refusalReport.errors -join ';') -notmatch 'P0_VERSIONED_SSH_SHORTCUT_WRONG_TARGET') {
                    throw 'P0_SSH_TAMPERED_SHORTCUT_WAS_NOT_REFUSED'
                }
            }
            finally {
                Set-PicotooTunnelShortcut -VersionRoot (Join-Path (Join-Path $dataRoot "versions") $versionB)
            }
            Write-Host 'P0_VERSIONED_SSH_SHORTCUT_TAMPER_REFUSED=PASS'
            Test-R7NativeFixture -DataRoot $dataRoot -DesktopDirectory $DesktopDirectory -EvidenceRoot $EvidenceRoot `
                -Name $Name -VersionA $versionA -VersionB $versionB -Manifest $fixtureManifest -Verify $verifierB -Rollback $rollbackB
        }

        if ([string]$fixtureManifest.validation_scope -eq 'windows-ui-preview') {
            # 原生负例 1：有 armed 标记但模式为 ALLOW，回滚必须在指针/快捷方式变更前拒绝。
            $heldJson = [IO.File]::ReadAllText($gate, [Text.UTF8Encoding]::new($false, $true))
            try {
                [IO.File]::WriteAllText($gate, '{"schema_version":"1.0","mode":"allow"}', [Text.UTF8Encoding]::new($false))
                # P0_PREVIEW_ROLLBACK_ALLOW_NOT_REFUSED：必须有精确原因和无副作用审计证据。
                Invoke-ExpectedRollbackRefusal -ScriptPath $rollbackB `
                    -DataRoot $dataRoot -DesktopDirectory $DesktopDirectory `
                    -ExpectedReason 'P0_ROLLBACK_HOLD_NOT_ARMED' `
                    -EvidencePath (Join-Path $EvidenceRoot "$Name-rollback-refusal-allow.json")
                [void](Assert-PointerVersions -DataRoot $dataRoot -CurrentVersion $versionB -PreviousVersion $versionA `
                    -CurrentProductVersion $productVersionB -PreviousProductVersion $productVersionA)
            }
            finally {
                [IO.File]::WriteAllText($gate, $heldJson, [Text.UTF8Encoding]::new($false))
            }

            # 原生负例 2：旧版不识别 P0 HOLD 时，绝不自动回滚并启动未知 Worker。
            $targetManifestPath = Join-Path $dataRoot "versions\\$versionA\\release-manifest.json"
            $targetOriginal = [IO.File]::ReadAllText($targetManifestPath, [Text.UTF8Encoding]::new($false, $true))
            try {
                $unknown = $targetOriginal | ConvertFrom-Json
                $unknown.validation_scope = 'full-release'
                Write-JsonUtf8 -Value $unknown -Path $targetManifestPath
                # P0_PREVIEW_ROLLBACK_UNVERIFIED_TARGET_ACCEPTED：必须有精确原因和无副作用审计证据。
                Invoke-ExpectedRollbackRefusal -ScriptPath $rollbackB `
                    -DataRoot $dataRoot -DesktopDirectory $DesktopDirectory `
                    -ExpectedReason 'P0_ROLLBACK_UNVERIFIED_OLD_WORKER_DENIED' `
                    -EvidencePath (Join-Path $EvidenceRoot "$Name-rollback-refusal-unknown-target.json")
                [void](Assert-PointerVersions -DataRoot $dataRoot -CurrentVersion $versionB -PreviousVersion $versionA `
                    -CurrentProductVersion $productVersionB -PreviousProductVersion $productVersionA)
            }
            finally {
                [IO.File]::WriteAllText($targetManifestPath, $targetOriginal, [Text.UTF8Encoding]::new($false))
            }
            # 原生负例 2b：目标虽然自称 UI Preview，但缺少 HOLD-aware 构建标记，同样禁止回滚。
            $markerOriginal = [IO.File]::ReadAllText($targetManifestPath, [Text.UTF8Encoding]::new($false, $true))
            try {
                $unmarked = $markerOriginal | ConvertFrom-Json
                $unmarked.p0_hold_aware = $false
                Write-JsonUtf8 -Value $unmarked -Path $targetManifestPath
                # P0_PREVIEW_ROLLBACK_UNMARKED_TARGET_ACCEPTED：必须有精确原因和无副作用审计证据。
                Invoke-ExpectedRollbackRefusal -ScriptPath $rollbackB `
                    -DataRoot $dataRoot -DesktopDirectory $DesktopDirectory `
                    -ExpectedReason 'P0_ROLLBACK_UNVERIFIED_OLD_WORKER_DENIED' `
                    -EvidencePath (Join-Path $EvidenceRoot "$Name-rollback-refusal-unmarked-target.json")
                [void](Assert-PointerVersions -DataRoot $dataRoot -CurrentVersion $versionB -PreviousVersion $versionA `
                    -CurrentProductVersion $productVersionB -PreviousProductVersion $productVersionA)
            }
            finally {
                [IO.File]::WriteAllText($targetManifestPath, $markerOriginal, [Text.UTF8Encoding]::new($false))
            }
            Write-Host 'P0_PREVIEW_ROLLBACK_HOLD_AND_OLD_WORKER_NEGATIVES=PASS'
        }

        Set-CorruptDesktopShortcut `
            -DesktopDirectory $DesktopDirectory `
            -ProductVersion $productVersionB
        [void](Invoke-ReleaseScript -ScriptPath $rollbackB -Arguments @(
            "-DataRoot", $dataRoot,
            "-DesktopDirectory", $DesktopDirectory,
            "-ActivationSelfTest",
            "-SuppressReportOpen"
        ))
        $rollback = Copy-ValidatedReport `
            -DataRoot $dataRoot `
            -Filter "phase2-rollback-*.json" `
            -Destination (Join-Path $EvidenceRoot "$Name-rollback-a.json") `
            -ExpectedStatus "pass"
        if (-not [bool]$rollback.shortcuts_verified -or
            [string]$rollback.restored_product_version -ne $productVersionA) {
            throw "ROLLBACK 没有恢复产品版本和快捷方式。"
        }
        $pointers = Assert-PointerVersions `
            -DataRoot $dataRoot `
            -CurrentVersion $versionA `
            -PreviousVersion $versionB `
            -CurrentProductVersion $productVersionA `
            -PreviousProductVersion $productVersionB
        $restoredA = @(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory)
        Assert-ShortcutSnapshotEqual -Expected $snapshotA -Actual $restoredA
        if ([string]$fixtureManifest.validation_scope -eq 'windows-ui-preview') {
            [void](Assert-PicotooTunnelShortcut -VersionRoot (Join-Path (Join-Path $dataRoot "versions") $versionA))
        }
        [void](Assert-PicotooShortcuts `
            -Executable ([string]$pointers.current.executable) `
            -ProductVersion $productVersionA `
            -DesktopDirectory $DesktopDirectory `
            -RequireNoLegacy)

        $beforeFailure = @(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory)
        [void](Invoke-ReleaseScript `
            -ScriptPath $installerFailure `
            -Arguments @(
                "-PackageRoot", $packageFailure,
                "-DataRoot", $dataRoot,
                "-DesktopDirectory", $DesktopDirectory,
                "-ActivationSelfTest",
                "-SuppressReportOpen"
            ) `
            -ExpectedExitCodes @(1))
        $failureReport = Copy-ValidatedReport `
            -DataRoot $dataRoot `
            -Filter "phase2-prebuilt-install-*.json" `
            -Destination (Join-Path $EvidenceRoot "$Name-activation-failure-recovery.json") `
            -ExpectedStatus "fail"
        if ($null -eq $failureReport.recovery_shortcuts -or
            [string]$failureReport.recovery_shortcuts.restore_mode -ne "pre-activation-snapshot") {
            throw "激活失败后没有按快照恢复快捷方式。"
        }
        if ([string]$fixtureManifest.validation_scope -eq 'windows-ui-preview' -and
            [string]$failureReport.recovery_activation -ne 'BLOCKED_OLD_WORKER_NOT_AUTOSTARTED') {
            throw 'P0_PREVIEW_FAILURE_MUST_NOT_AUTO_START_OLD_WORKER'
        }
        $afterFailure = @(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory)
        Assert-ShortcutSnapshotEqual -Expected $beforeFailure -Actual $afterFailure
        if ([string]$fixtureManifest.validation_scope -eq 'windows-ui-preview') {
            # 失败恢复后不允许保留之前 B 版本的安全连接入口。
            [void](Assert-PicotooTunnelShortcut -VersionRoot (Join-Path (Join-Path $dataRoot "versions") $versionA))
        }
        $restoredPointers = Assert-PointerVersions `
            -DataRoot $dataRoot `
            -CurrentVersion $versionA `
            -PreviousVersion $versionB `
            -CurrentProductVersion $productVersionA `
            -PreviousProductVersion $productVersionB
        [void](Assert-PicotooShortcuts `
            -Executable ([string]$restoredPointers.current.executable) `
            -ProductVersion $productVersionA `
            -DesktopDirectory $DesktopDirectory `
            -RequireNoLegacy)

        if ([string]$fixtureManifest.validation_scope -eq 'windows-ui-preview') {
            # 原生负例 3：失败恢复至未知旧版时，应仅保留手动快捷方式，绝不能开机自动重启 Worker。
            $oldManifestPath = Join-Path $dataRoot "versions\\$versionA\\release-manifest.json"
            $oldOriginal = [IO.File]::ReadAllText($oldManifestPath, [Text.UTF8Encoding]::new($false, $true))
            try {
                $oldMetadata = $oldOriginal | ConvertFrom-Json
                # 回归历史 UI Preview 未声明 HOLD-aware 的情况，即使 scope 字符串相同也不得开机自启。
                $oldMetadata.p0_hold_aware = $false
                Write-JsonUtf8 -Value $oldMetadata -Path $oldManifestPath
                [void](Invoke-ReleaseScript -ScriptPath $installerFailure -Arguments @(
                    '-PackageRoot', $packageFailure,
                    '-DataRoot', $dataRoot,
                    '-DesktopDirectory', $DesktopDirectory,
                    '-ActivationSelfTest', '-SuppressReportOpen'
                ) -ExpectedExitCodes @(1))
                $unsafeRecovery = Copy-ValidatedReport -DataRoot $dataRoot `
                    -Filter 'phase2-prebuilt-install-*.json' `
                    -Destination (Join-Path $EvidenceRoot "$Name-legacy-startup-refusal.json") `
                    -ExpectedStatus 'fail'
                if ([string]$unsafeRecovery.recovery_startup -ne 'DISABLED_UNVERIFIED_OLD_WORKER') {
                    throw 'P0_LEGACY_WORKER_STARTUP_WAS_NOT_DISABLED'
                }
                $afterUnsafe = @(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory)
                if (@($afterUnsafe | Where-Object location -eq 'startup').Count -ne 0) {
                    throw 'P0_LEGACY_STARTUP_SHORTCUT_STILL_PRESENT'
                }
                [void](Assert-PointerVersions -DataRoot $dataRoot -CurrentVersion $versionA -PreviousVersion $versionB `
                    -CurrentProductVersion $productVersionA -PreviousProductVersion $productVersionB)
                Write-Host 'P0_PREVIEW_UNVERIFIED_LEGACY_AUTOSTART_DISABLED=PASS'
            }
            finally {
                [IO.File]::WriteAllText($oldManifestPath, $oldOriginal, [Text.UTF8Encoding]::new($false))
            }
        }

        Write-Host "PHASE2_WINDOWS_LIFECYCLE_FIXTURE=PASS | $Name"
    }
    finally {
        $env:APPDATA      = $originalAppData
        $env:LOCALAPPDATA = $originalLocalAppData
    }
}

$desktopRoot = Split-Path -Parent $PSScriptRoot
$repoRoot = Split-Path -Parent (Split-Path -Parent $desktopRoot)
$canonicalProductVersionFile = Join-Path $repoRoot "src\picotoopet_core\product-version.txt"
if (-not (Test-Path -LiteralPath $canonicalProductVersionFile -PathType Leaf)) {
    throw "缺少唯一产品版本源：$canonicalProductVersionFile"
}
$expectedProductVersion = [System.IO.File]::ReadAllText(
    $canonicalProductVersionFile,
    [System.Text.UTF8Encoding]::new($false, $true)).Trim()
if ($expectedProductVersion -notmatch '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$') {
    throw "唯一产品版本源不是四段数字：$expectedProductVersion"
}

if ([string]::IsNullOrWhiteSpace($ReleaseRoot)) {
    $ReleaseRoot = Join-Path $desktopRoot "artifacts\release"
}
$ReleaseRoot = [System.IO.Path]::GetFullPath($ReleaseRoot)
$zip = Get-ChildItem -LiteralPath $ReleaseRoot -Filter "PicotooPet-Phase2-Windows-Prebuilt-*.zip" -File |
    Sort-Object LastWriteTimeUtc -Descending |
    Select-Object -First 1
if ($null -eq $zip) {
    throw "未找到 Phase 2 Windows 预编译 ZIP。"
}

$tempRoot     = Join-Path $env:TEMP "picotoo-release-test-$([Guid]::NewGuid().ToString('N'))"
$expandRoot   = Join-Path $tempRoot "expanded"
$fixtureRoot  = Join-Path $tempRoot "fixtures"
$evidenceRoot = Join-Path $ReleaseRoot "fixture-evidence"
New-Item -ItemType Directory -Path $expandRoot, $fixtureRoot -Force | Out-Null
if (Test-Path -LiteralPath $evidenceRoot) {
    Remove-Item -LiteralPath $evidenceRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $evidenceRoot -Force | Out-Null

try {
    Expand-Archive -LiteralPath $zip.FullName -DestinationPath $expandRoot -Force
    $topFiles = @(Get-ChildItem -LiteralPath $expandRoot -File)
    $topDirectories = @(Get-ChildItem -LiteralPath $expandRoot -Directory)
    if ($topFiles.Count -ne 0 -or $topDirectories.Count -ne 1) {
        throw "ZIP 必须只包含一个顶层目录。"
    }
    $packageRoot = $topDirectories[0].FullName
    $manifestPath = Join-Path $packageRoot "release-manifest.json"
    $payloadRoot  = Join-Path $packageRoot "payload"
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "ZIP 顶层目录缺少 release-manifest.json。"
    }
    $manifest = Read-JsonUtf8 -Path $manifestPath
    if ([string]$manifest.release_type -ne "prebuilt") {
        throw "发布类型不是 prebuilt。"
    }
    if ([string]$manifest.target -ne "win-x64") {
        throw "发布目标不是 win-x64。"
    }
    if ([string]$manifest.product_version -ne $expectedProductVersion) {
        throw "正式包 product_version 不是 $expectedProductVersion。"
    }
    if ($zip.Name -notlike "*-$($manifest.product_version)-*") {
        throw "正式 ZIP 名称没有产品版本。"
    }
    if (-not [bool]$manifest.native_ci_verified) {
        throw "发布清单没有 native_ci_verified=true。"
    }
    if (-not [bool]$manifest.user_install_allowed) {
        throw "发布清单没有 user_install_allowed=true。"
    }
    Assert-ManifestFiles -Manifest $manifest -PayloadRoot $payloadRoot

    $installer = Join-Path $packageRoot "Install-Phase2Prebuilt.ps1"
    $verifier  = Join-Path $packageRoot "Verify-Phase2Prebuilt.ps1"
    $rollback  = Join-Path $packageRoot "Rollback-Phase2Prebuilt.ps1"
    $common    = Join-Path $packageRoot "Phase2Prebuilt.Common.ps1"
    foreach ($script in @($installer, $verifier, $rollback, $common)) {
        Assert-PowerShellSyntax -Path $script
    }

    foreach ($vbsName in @(
        "INSTALL_PHASE2_WINDOWS.vbs",
        "VERIFY_PHASE2_WINDOWS.vbs",
        "ROLLBACK_PHASE2_WINDOWS.vbs")) {
        $vbsPath = Join-Path $packageRoot $vbsName
        $vbsBytes = [System.IO.File]::ReadAllBytes($vbsPath)
        if ($vbsBytes.Length -ge 3 -and
            $vbsBytes[0] -eq 0xEF -and
            $vbsBytes[1] -eq 0xBB -and
            $vbsBytes[2] -eq 0xBF) {
            throw "$vbsName 含 UTF-8 BOM。"
        }
    }

    $preflightRoot    = Join-Path $fixtureRoot "preflight"
    $preflightData    = Join-Path $preflightRoot "data"
    $preflightDesktop = Join-Path $preflightRoot "Desktop"
    $preflightAppData = Join-Path $preflightRoot "AppData\Roaming"
    $originalAppData  = $env:APPDATA
    try {
        $env:APPDATA = $preflightAppData
        [void](Invoke-ReleaseScript -ScriptPath $installer -Arguments @(
            "-PackageRoot", $packageRoot,
            "-DataRoot", $preflightData,
            "-DesktopDirectory", $preflightDesktop,
            "-PreflightOnly",
            "-SuppressReportOpen"
        ))
    }
    finally {
        $env:APPDATA = $originalAppData
    }
    [void](Copy-ValidatedReport `
        -DataRoot $preflightData `
        -Filter "phase2-prebuilt-install-*.json" `
        -Destination (Join-Path $evidenceRoot "preflight-install.json") `
        -ExpectedStatus "pass")

    $appExecutable  = Join-Path $payloadRoot "Picotoo Pet AI.exe"
    $diagExecutable = Join-Path $payloadRoot "tools\diagnostics\PicotooPet.Desktop.Diagnostics.exe"
    $selfTestPath   = Join-Path $tempRoot "desktop-self-test.json"
    [void](Invoke-CheckedProcess -FilePath $appExecutable -Arguments @(
        "--self-test", "--self-test-output", $selfTestPath
    ) -TimeoutSeconds 60)
    [void](Invoke-CheckedProcess -FilePath $diagExecutable -Arguments @(
        "--self-test"
    ) -TimeoutSeconds 30)
    if (-not (Test-Path -LiteralPath $selfTestPath -PathType Leaf)) {
        throw "桌面自检报告缺失。"
    }
    $selfTest = Read-JsonUtf8 -Path $selfTestPath
    if ([string]$selfTest.status -ne "pass" -or
        [string]$selfTest.product_version -ne $expectedProductVersion) {
        throw "桌面自检报告产品版本不是 pass/$expectedProductVersion。"
    }

    $normalDesktop = Join-Path $fixtureRoot "normal\User\Desktop"
    $redirectedDesktop = Join-Path $fixtureRoot "redirected-OneDrive\User\OneDrive\Desktop"
    Invoke-LifecycleFixture `
        -Name "normal" `
        -DesktopDirectory $normalDesktop `
        -SourcePackageRoot $packageRoot `
        -FixtureRoot $fixtureRoot `
        -EvidenceRoot $evidenceRoot
    Invoke-LifecycleFixture `
        -Name "redirected-OneDrive" `
        -DesktopDirectory $redirectedDesktop `
        -SourcePackageRoot $packageRoot `
        -FixtureRoot $fixtureRoot `
        -EvidenceRoot $evidenceRoot

    $evidenceFiles = @(Get-ChildItem -LiteralPath $evidenceRoot -Filter "*.json" -File)
    if ($evidenceFiles.Count -lt 11) {
        throw "生命周期证据数量不足：$($evidenceFiles.Count)"
    }

    Write-Host "PHASE2_WINDOWS_RELEASE_TEST=PASS"
    Write-Host "PHASE23_TASK_CENTER_PACKAGE_TEST=PASS"
    Write-Host "PHASE23_PRODUCT_VERSION_PACKAGE_TEST=PASS"
    Write-Host "PHASE2_WINDOWS_INSTALL_VERIFY_ROLLBACK=PASS"
    Write-Host "PRODUCT_VERSION=$($manifest.product_version)"
    Write-Host "PACKAGE=$($zip.FullName)"
}
finally {
    Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue
}
