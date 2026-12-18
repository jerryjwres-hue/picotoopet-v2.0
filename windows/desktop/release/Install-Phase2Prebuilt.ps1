# Phase 2 Windows 预编译安装器；用户电脑不执行源码编译、不安装 SDK。
[CmdletBinding()]
param(
    [string]$PackageRoot = $PSScriptRoot,
    [string]$DataRoot = "",
    [string]$DesktopDirectory = "",
    [switch]$EnableUnattendedMaintenanceExit,
    [switch]$DisableUnattendedMaintenanceExit,
    [switch]$PreflightOnly,
    [switch]$ActivationSelfTest,
    [switch]$SuppressReportOpen
)

if ($EnableUnattendedMaintenanceExit -and $DisableUnattendedMaintenanceExit) {
    throw 'CONFLICTING_MAINTENANCE_EXIT_POLICY'
}
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ProgressPreference    = "Continue"
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)

$commonScript = Join-Path $PSScriptRoot "Phase2Prebuilt.Common.ps1"
if (-not (Test-Path -LiteralPath $commonScript -PathType Leaf)) {
    throw "安装包缺少 Phase2Prebuilt.Common.ps1。"
}
. $commonScript

if ([string]::IsNullOrWhiteSpace($DataRoot)) {
    $DataRoot = Join-Path $env:LOCALAPPDATA "PicotooPetV2\DesktopApp"
}
$DataRoot = [System.IO.Path]::GetFullPath($DataRoot)

$dataRoot         = $DataRoot
$versionsRoot     = Join-Path $dataRoot "versions"
$reportsRoot      = Join-Path $dataRoot "reports"
$logsRoot         = Join-Path $dataRoot "logs"
$currentPath      = Join-Path $dataRoot "current_version.json"
$previousPath     = Join-Path $dataRoot "previous_version.json"
$statePath        = Join-Path $dataRoot "install-state.json"
$manifestPath     = Join-Path $PackageRoot "release-manifest.json"
$payloadRoot      = Join-Path $PackageRoot "payload"
$timestamp        = Get-Date -Format "yyyyMMdd-HHmmss-fff"
$reportPath       = Join-Path $reportsRoot "phase2-prebuilt-install-$timestamp.json"
$logPath          = Join-Path $logsRoot "phase2-prebuilt-install-$timestamp.log"
$activationReport = Join-Path $reportsRoot "phase2-prebuilt-activation-$timestamp.json"
$installMutex     = [System.Threading.Mutex]::new($false, "Global\PicotooPetV2.Phase2Installer")
$mutexOwned       = $false
$previousCurrent  = $null
$previousPrevious = $null
$activationStarted = $false
$script:StrictP0Activation = $false
$hadCurrentPointer  = Test-Path -LiteralPath $currentPath
$hadPreviousPointer = Test-Path -LiteralPath $previousPath
$stagingPath        = $null
$finalPath          = $null
$productVersion     = ""
$preActivationShortcutState = @()

New-Item -ItemType Directory -Path $versionsRoot, $reportsRoot, $logsRoot -Force | Out-Null

function ConvertTo-NativeArgument {
    param([Parameter(Mandatory)][string]$Value)

    if ($Value -notmatch '[\s"]') { return $Value }
    return '"' + ($Value -replace '"', '\\"') + '"'
}

function Write-Utf8NoBom {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Value
    )

    $encoding = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($Path, $Value, $encoding)
}

function Read-JsonUtf8 {
    param([Parameter(Mandatory)][string]$Path)

    $encoding = [System.Text.UTF8Encoding]::new($false, $true)
    try {
        $json = [System.IO.File]::ReadAllText($Path, $encoding)
        return ($json | ConvertFrom-Json)
    }
    catch {
        throw "JSON 解析失败：$Path | $($_.Exception.Message)"
    }
}

function Write-JsonAtomic {
    param(
        [Parameter(Mandatory)]$Value,
        [Parameter(Mandatory)][string]$Path
    )

    $temporary = "$Path.tmp"
    Write-Utf8NoBom -Path $temporary -Value ($Value | ConvertTo-Json -Depth 30)
    Move-Item -LiteralPath $temporary -Destination $Path -Force
}

function Write-InstallLog {
    param(
        [Parameter(Mandatory)][string]$Level,
        [Parameter(Mandatory)][string]$Message
    )

    $line = "{0}`t{1}`t{2}" -f (Get-Date).ToUniversalTime().ToString("o"), $Level, $Message
    [System.IO.File]::AppendAllText(
        $logPath,
        $line + [Environment]::NewLine,
        [System.Text.UTF8Encoding]::new($false))
}

function Write-InstallProgress {
    param(
        [Parameter(Mandatory)][ValidateRange(0, 100)][int]$Percent,
        [Parameter(Mandatory)][string]$Stage,
        [Parameter(Mandatory)][string]$Detail
    )

    $state = [ordered]@{
        schema_version = "2.3.0"
        updated_at     = (Get-Date).ToUniversalTime().ToString("o")
        status         = if ($Percent -eq 100) { "completed" } else { "running" }
        percent        = $Percent
        stage          = $Stage
        detail         = $Detail
        report         = $reportPath
        log            = $logPath
    }
    Write-JsonAtomic -Value $state -Path $statePath
    Write-Progress -Activity "Picotoo Pet V2 Windows Desktop" -Status "$Stage - $Detail" -PercentComplete $Percent
    Write-Host ("[{0,3}%] {1} - {2}" -f $Percent, $Stage, $Detail)
    Write-InstallLog -Level "INFO" -Message "$Percent% | $Stage | $Detail"
}

function Assert-ManifestFiles {
    param(
        [Parameter(Mandatory)]$Manifest,
        [Parameter(Mandatory)][string]$Root
    )

    foreach ($entry in $Manifest.files) {
        $relative = [string]$entry.path
        if ([string]::IsNullOrWhiteSpace($relative) -or
            $relative.Contains("..") -or
            [System.IO.Path]::IsPathRooted($relative)) {
            throw "发布清单包含非法路径：$relative"
        }
        $path = Join-Path $Root ($relative -replace '/', [System.IO.Path]::DirectorySeparatorChar)
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "发布文件缺失：$relative"
        }
        $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne [string]$entry.sha256) {
            throw "发布文件 SHA-256 不一致：$relative"
        }
        if ((Get-Item -LiteralPath $path).Length -ne [long]$entry.size_bytes) {
            throw "发布文件大小不一致：$relative"
        }
    }
}

function Read-InstalledProductVersion {
    param([Parameter(Mandatory)][string]$Root)

    $versionFile = Join-Path $Root "product-version.txt"
    if (-not (Test-Path -LiteralPath $versionFile -PathType Leaf)) {
        throw "版本目录缺少 product-version.txt：$Root"
    }
    $value = [System.IO.File]::ReadAllText(
        $versionFile,
        [System.Text.UTF8Encoding]::new($false, $true)).Trim()
    return Assert-PicotooProductVersion -ProductVersion $value
}

function Invoke-ActivationCheck {
    param(
        [Parameter(Mandatory)][string]$Executable,
        [Parameter(Mandatory)][string]$WorkingDirectory,
        [string]$ExpectedProductVersion = "",
        [switch]$SelfTest
    )

    if ($script:StrictP0Activation) {
        # 最后一次读取持久 HOLD；安装后启动不可依赖安装前的过期授权状态。
        Assert-PicotooP0HoldForActivation
        # 影视预览严禁强杀正在持有 Comfy Job 的同一 EXE Worker。
        if (@(Get-CimInstance Win32_Process -Filter "Name = 'Picotoo Pet AI.exe'").Count -gt 0) {
            throw 'P0_PREVIEW_ACTIVE_GPU_WORKER_NO_FORCE_KILL'
        }
    }
    else {
        # 完整传统版沿用原有升级清理；不改变它的独立发布行为。
        Get-Process -Name "Picotoo Pet AI" -ErrorAction SilentlyContinue | Stop-Process -Force
    }
    if ($SelfTest) {
        $arguments = @("--self-test", "--self-test-output", $activationReport)
        $argumentLine = ($arguments | ForEach-Object { ConvertTo-NativeArgument -Value $_ }) -join ' '
        $process = Start-Process -FilePath $Executable -ArgumentList $argumentLine `
            -WorkingDirectory $WorkingDirectory -WindowStyle Hidden -Wait -PassThru
        if ($process.ExitCode -ne 0) {
            throw "激活自检失败，退出码 $($process.ExitCode)。"
        }
        if (-not (Test-Path -LiteralPath $activationReport -PathType Leaf)) {
            throw "激活自检未生成报告。"
        }
        $selfTestReport = Read-JsonUtf8 -Path $activationReport
        if ([string]$selfTestReport.status -ne "pass") {
            throw "激活自检报告不是 pass。"
        }
        if (-not [string]::IsNullOrWhiteSpace($ExpectedProductVersion) -and
            [string]$selfTestReport.product_version -ne $ExpectedProductVersion) {
            throw "激活自检产品版本不一致：expected=$ExpectedProductVersion actual=$($selfTestReport.product_version)"
        }
        return [pscustomobject][ordered]@{
            mode        = "self-test"
            status      = "pass"
            report      = $activationReport
            process_id  = $process.Id
        }
    }

    $process = Start-Process -FilePath $Executable -WorkingDirectory $WorkingDirectory -PassThru
    Start-Sleep -Seconds 2
    $process.Refresh()
    if ($process.HasExited) {
        throw "Picotoo Pet AI 启动后立即退出，退出码 $($process.ExitCode)。"
    }
    return [pscustomobject][ordered]@{
        mode        = "interactive"
        status      = "pass"
        report      = $null
        process_id  = $process.Id
    }
}

function Restore-PreviousActivation {
    if ($null -ne $previousCurrent) {
        Write-JsonAtomic -Value $previousCurrent -Path $currentPath
    }
    else {
        Remove-Item -LiteralPath $currentPath -Force -ErrorAction SilentlyContinue
    }

    $restoredState = Restore-PicotooManagedShortcutSnapshot `
        -ShortcutState $preActivationShortcutState `
        -DesktopDirectory $DesktopDirectory
    if ($script:StrictP0Activation) {
        # 仅影视预览恢复 SSH 入口；传统桌宠 Full Release 不得被该扩展修改。
        $oldVersionRoot = if ($null -ne $previousCurrent) { [string]$previousCurrent.path } else { "" }
        Set-PicotooTunnelShortcut -VersionRoot $oldVersionRoot
    }
    if ($script:StrictP0Activation -and $null -ne $previousCurrent) {
        # 原有旧版本如不认识 HOLD，恢复开机自启会在下次登录偷偷启动 Worker。
        $safePrevious = $false
        try {
            $previousManifestFile = Join-Path ([string]$previousCurrent.path) 'release-manifest.json'
            if (Test-Path -LiteralPath $previousManifestFile -PathType Leaf) {
                $previousManifest = Read-JsonUtf8 -Path $previousManifestFile
                # 旧 UI Preview 也可能不懂 P0 HOLD；必须有新版原生构建声明才能保留 Startup。
                $safePrevious = (
                    [string]$previousManifest.validation_scope -ceq 'windows-ui-preview' -and
                    $previousManifest.p0_hold_aware -eq $true
                )
            }
        }
        catch {
            $safePrevious = $false
        }
        if (-not $safePrevious) {
            foreach ($managed in @(Get-PicotooManagedShortcutFiles -DesktopDirectory $DesktopDirectory)) {
                if ([string]$managed.location -eq 'startup') {
                    Remove-Item -LiteralPath ([string]$managed.file.FullName) -Force
                }
            }
            $restoredState = @(Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory)
            $report.recovery_startup = 'DISABLED_UNVERIFIED_OLD_WORKER'
        }
    }
    $report.recovery_shortcuts = [ordered]@{
        restore_mode = "pre-activation-snapshot"
        shortcut_state = @($restoredState)
    }

    if ($null -ne $previousCurrent) {
        $previousProductVersion = ""
        if ($previousCurrent.PSObject.Properties.Name -contains "product_version") {
            $previousProductVersion = [string]$previousCurrent.product_version
        }
        elseif (Test-Path -LiteralPath (Join-Path ([string]$previousCurrent.path) "product-version.txt") -PathType Leaf) {
            $previousProductVersion = Read-InstalledProductVersion -Root ([string]$previousCurrent.path)
        }
        if ($script:StrictP0Activation) {
            # 未验证的旧版本未必懂 HOLD；失败恢复只还原指针与快捷方式，禁止启动旧 Worker。
            $report.recovery_activation = 'BLOCKED_OLD_WORKER_NOT_AUTOSTARTED'
        }
        else {
            Invoke-ActivationCheck `
                -Executable ([string]$previousCurrent.executable) `
                -WorkingDirectory ([string]$previousCurrent.path) `
                -ExpectedProductVersion $previousProductVersion `
                -SelfTest:$ActivationSelfTest | Out-Null
        }
    }

    if ($hadPreviousPointer -and $null -ne $previousPrevious) {
        Write-JsonAtomic -Value $previousPrevious -Path $previousPath
    }
    else {
        Remove-Item -LiteralPath $previousPath -Force -ErrorAction SilentlyContinue
    }
}

$report = [ordered]@{
    schema_version           = "2.3.0"
    generated_at             = (Get-Date).ToUniversalTime().ToString("o")
    status                   = "running"
    version                  = $null
    product_version          = $null
    install_path             = $null
    data_root                = $dataRoot
    log                      = $logPath
    executable_sha256        = $null
    diagnostic_sha256        = $null
    desktop_shortcut         = $null
    desktop_shortcut_created = $false
    shortcut_paths           = $null
    shortcut_state           = @()
    shortcuts_verified       = $false
    activation               = $null
    recovery_shortcuts       = $null
    recovery_activation      = $null
    recovery_startup         = $null
    source_build_on_user_pc  = $false
    error                    = $null
}

$exitCode = 1
try {
    try {
        $mutexOwned = $installMutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        $mutexOwned = $true
    }
    if (-not $mutexOwned) { throw "已有 Phase 2 安装或回滚正在运行。" }

    Write-InstallProgress -Percent 5 -Stage "校验安装包" -Detail "读取预编译发布清单"
    if (-not (Test-Path -LiteralPath $manifestPath -PathType Leaf)) {
        throw "安装包缺少 release-manifest.json。"
    }
    if (-not (Test-Path -LiteralPath $payloadRoot -PathType Container)) {
        throw "安装包缺少 payload 目录。"
    }
    $manifest = Read-JsonUtf8 -Path $manifestPath
    if ([string]$manifest.release_type -ne "prebuilt") { throw "安装包不是预编译发布类型。" }
    if ([string]$manifest.target -ne "win-x64")       { throw "安装包目标不是 win-x64。" }
    if ([string]$manifest.version -notmatch '^[A-Za-z0-9._-]+$') {
        throw "安装包版本号非法。"
    }
    if (-not ($manifest.PSObject.Properties.Name -contains "product_version")) {
        throw "发布清单缺少 product_version。"
    }
    $productVersion = Assert-PicotooProductVersion -ProductVersion ([string]$manifest.product_version)
    # 仅作用于可选 UI 影视预览；旧桌宠完整发行仍保持独立原逻辑。
    $script:StrictP0Activation = ([string]$manifest.validation_scope -eq 'windows-ui-preview')
    if (($EnableUnattendedMaintenanceExit -or $DisableUnattendedMaintenanceExit) -and
        -not $script:StrictP0Activation) {
        throw 'MAINTENANCE_EXIT_REQUIRES_STRICT_PREVIEW'
    }
    if (($EnableUnattendedMaintenanceExit -or $DisableUnattendedMaintenanceExit) -and -not $ActivationSelfTest) {
        throw 'MAINTENANCE_EXIT_POLICY_REQUIRES_ACTIVATION_SELF_TEST'
    }
    if ($manifest.PSObject.Properties.Name -contains "user_install_allowed" -and
        -not [bool]$manifest.user_install_allowed) {
        throw "发布清单不允许用户安装。"
    }

    $versionId              = [string]$manifest.version
    $report.version         = $versionId
    $report.product_version = $productVersion
    $finalPath              = Join-Path $versionsRoot $versionId
    $stagingPath            = Join-Path $versionsRoot ".staging-$versionId-$PID"
    $report.install_path    = $finalPath
    Assert-ManifestFiles -Manifest $manifest -Root $payloadRoot
    $payloadProductVersion = Read-InstalledProductVersion -Root $payloadRoot
    if ($payloadProductVersion -ne $productVersion) {
        throw "发布清单与 payload 产品版本不一致。"
    }

    if ($PreflightOnly) {
        $report.status = "pass"
        Write-JsonAtomic -Value $report -Path $reportPath
        Write-InstallProgress -Percent 100 -Stage "预检完成" -Detail "严格 UTF-8、产品版本、文件大小与 SHA-256 校验通过"
        $exitCode = 0
        return
    }

    if ([string]$manifest.validation_scope -eq "windows-ui-preview") {
        # UiPreview activation launches the app; fail closed before installation if not armed.
        $bootstrap = Join-Path $PSScriptRoot 'Prepare-P0ThreeShotHold.ps1'
        if (-not (Test-Path -LiteralPath $bootstrap -PathType Leaf)) {
            throw 'P0_PREVIEW_HOLD_BOOTSTRAP_MISSING'
        }
        if ([string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
            throw 'P0_PREVIEW_HOLD_LOCALAPPDATA_MISSING'
        }
        $gateFile = Join-Path $env:LOCALAPPDATA 'PicotooPetV2\\MediaWorker\\v1\\three-shot-acceptance.json'
        $armedFile = $gateFile + '.armed'
        if (-not (Test-Path -LiteralPath $gateFile -PathType Leaf) -or
            -not (Test-Path -LiteralPath $armedFile -PathType Leaf)) {
            throw 'P0_PREVIEW_HOLD_FIRST_REQUIRED: run Prepare-P0ThreeShotHold.ps1 before installation'
        }
        foreach ($file in @($gateFile, $armedFile)) {
            if (((Get-Item -LiteralPath $file -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw 'P0_PREVIEW_HOLD_REPARSE_PATH'
            }
        }
        try {
            $gateConfig = Get-Content -LiteralPath $gateFile -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
        }
        catch { throw 'P0_PREVIEW_HOLD_INVALID' }
        if ($gateConfig.schema_version -ne '1.0' -or $gateConfig.mode -ne 'hold' -or
            [IO.File]::ReadAllBytes($armedFile).Length -lt 1) {
            throw 'P0_PREVIEW_HOLD_NOT_ARMED'
        }
        if (@(Get-CimInstance Win32_Process -Filter "Name = 'Picotoo Pet AI.exe'").Count -gt 0) {
            throw 'P0_PREVIEW_EXISTING_GUI_OR_WORKER_RUNNING'
        }
        Write-Host 'P0_PREVIEW_INSTALL_HOLD_FIRST=PASS; ARMED=PASS'
    }

    Write-InstallProgress -Percent 20 -Stage "检查当前版本" -Detail "保存可回滚版本指针和快捷方式状态"
    if ($hadCurrentPointer) {
        $previousCurrent = Read-JsonUtf8 -Path $currentPath
    }
    if ($hadPreviousPointer) {
        $previousPrevious = Read-JsonUtf8 -Path $previousPath
    }
    $preActivationShortcutState = @(
        Get-PicotooManagedShortcutSnapshot -DesktopDirectory $DesktopDirectory
    )

    if (-not (Test-Path -LiteralPath $finalPath -PathType Container)) {
        Write-InstallProgress -Percent 35 -Stage "安装预编译文件" -Detail "复制到版本暂存目录"
        if (Test-Path -LiteralPath $stagingPath) {
            Remove-Item -LiteralPath $stagingPath -Recurse -Force
        }
        New-Item -ItemType Directory -Path $stagingPath -Force | Out-Null
        Copy-Item -Path (Join-Path $payloadRoot "*") -Destination $stagingPath -Recurse -Force
        Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $stagingPath "release-manifest.json") -Force

        Write-InstallProgress -Percent 55 -Stage "校验已安装文件" -Detail "重新计算 SHA-256、文件大小和产品版本"
        Assert-ManifestFiles -Manifest $manifest -Root $stagingPath
        if ((Read-InstalledProductVersion -Root $stagingPath) -ne $productVersion) {
            throw "暂存目录产品版本不一致。"
        }
        Move-Item -LiteralPath $stagingPath -Destination $finalPath
    }
    else {
        Write-InstallProgress -Percent 55 -Stage "复用已验证版本" -Detail "版本目录已存在，重新校验"
        Assert-ManifestFiles -Manifest $manifest -Root $finalPath
        if ((Read-InstalledProductVersion -Root $finalPath) -ne $productVersion) {
            throw "已安装目录产品版本不一致。"
        }
        Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $finalPath "release-manifest.json") -Force
    }

    $executable = Join-Path $finalPath "Picotoo Pet AI.exe"
    $diagnostic = Join-Path $finalPath "tools\diagnostics\PicotooPet.Desktop.Diagnostics.exe"
    $appEntry   = $manifest.files | Where-Object {
        [string]$_.path -eq "Picotoo Pet AI.exe"
    } | Select-Object -First 1
    $diagEntry  = $manifest.files | Where-Object {
        [string]$_.path -eq "tools/diagnostics/PicotooPet.Desktop.Diagnostics.exe"
    } | Select-Object -First 1
    $versionEntry = $manifest.files | Where-Object {
        [string]$_.path -eq "product-version.txt"
    } | Select-Object -First 1
    if ($null -eq $appEntry -or $null -eq $diagEntry -or $null -eq $versionEntry) {
        throw "发布清单缺少主程序、诊断程序或产品版本文件。"
    }

    Write-InstallProgress -Percent 70 -Stage "激活新版本" -Detail "原子更新指针和三处版本快捷方式"
    $activationStarted = $true
    if ($null -ne $previousCurrent -and [string]$previousCurrent.version -ne $versionId) {
        $previousCurrent | Add-Member -NotePropertyName "shortcut_state" `
            -NotePropertyValue @($preActivationShortcutState) -Force
        if (-not ($previousCurrent.PSObject.Properties.Name -contains "product_version")) {
            $previousVersionFile = Join-Path ([string]$previousCurrent.path) "product-version.txt"
            if (Test-Path -LiteralPath $previousVersionFile -PathType Leaf) {
                $previousProductVersion = Read-InstalledProductVersion -Root ([string]$previousCurrent.path)
                $previousCurrent | Add-Member -NotePropertyName "product_version" `
                    -NotePropertyValue $previousProductVersion -Force
            }
        }
        Write-JsonAtomic -Value $previousCurrent -Path $previousPath
    }

    Set-PicotooShortcuts `
        -Executable $executable `
        -ProductVersion $productVersion `
        -DesktopDirectory $DesktopDirectory | Out-Null
    $shortcutValidation = Assert-PicotooShortcuts `
        -Executable $executable `
        -ProductVersion $productVersion `
        -DesktopDirectory $DesktopDirectory `
        -RequireNoLegacy
    $currentPointer = [ordered]@{
        version           = $versionId
        product_version   = $productVersion
        path              = $finalPath
        executable        = $executable
        activated_at      = (Get-Date).ToUniversalTime().ToString("o")
        executable_sha256 = [string]$appEntry.sha256
        diagnostic_sha256 = [string]$diagEntry.sha256
        shortcut_state    = @($shortcutValidation.shortcut_state)
    }
    Write-JsonAtomic -Value $currentPointer -Path $currentPath
    if ($script:StrictP0Activation) {
        # 只有已验证的当前 payload 提供安全连接；不启动 SSH，不为开机自启注册任务。
        Set-PicotooTunnelShortcut -VersionRoot $finalPath
        [void](Assert-PicotooTunnelShortcut -VersionRoot $finalPath)
    }
    $report.shortcut_paths           = $shortcutValidation.shortcut_paths
    $report.shortcut_state           = @($shortcutValidation.shortcut_state)
    $report.shortcuts_verified       = [bool]$shortcutValidation.shortcuts_verified
    $report.desktop_shortcut         = [string]$shortcutValidation.shortcut_paths.desktop
    $report.desktop_shortcut_created = $true

    Write-InstallProgress -Percent 85 -Stage "启动应用" -Detail "执行新版本激活健康检查"
    $report.activation = Invoke-ActivationCheck `
        -Executable $executable `
        -WorkingDirectory $finalPath `
        -ExpectedProductVersion $productVersion `
        -SelfTest:$ActivationSelfTest

    $report.status            = "pass"
    $report.executable_sha256 = [string]$appEntry.sha256
    $report.diagnostic_sha256 = [string]$diagEntry.sha256
    Write-JsonAtomic -Value $report -Path $reportPath
    # Per-user maintenance policy is not a version pointer: rollback must not resurrect a revoked grant.
    # The only write happens AFTER successful activation; a dry/preflight run never opts in.
    if ($EnableUnattendedMaintenanceExit -or $DisableUnattendedMaintenanceExit) {
        $policyPath = Join-Path $dataRoot 'maintenance-exit-policy.v1'
        if ((Get-Item -LiteralPath $dataRoot -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw 'MAINTENANCE_EXIT_POLICY_REPARSE_ROOT'
        }
        if (Test-Path -LiteralPath $policyPath) {
            if ((Get-Item -LiteralPath $policyPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'MAINTENANCE_EXIT_POLICY_REPARSE_FILE'
            }
        }
        $policyTemp = Join-Path $dataRoot ([IO.Path]::GetRandomFileName())
        $policyFile = [IO.File]::Open($policyTemp, 'CreateNew', 'Write', 'None')
        try {
            try {
                $value = if ($EnableUnattendedMaintenanceExit) { 'ENABLED' } else { 'DISABLED' }
                $bytes = [Text.Encoding]::ASCII.GetBytes("PICOTOOPET_MAINTENANCE_EXIT_V1=$value")
                $policyFile.Write($bytes, 0, $bytes.Length)
                $policyFile.Flush($true)
            }
            finally { $policyFile.Dispose() }
            # Both .NET Framework (Windows PowerShell 5.1) and PowerShell 7 support these overloads.
            if ([IO.File]::Exists($policyPath)) {
                [IO.File]::Replace($policyTemp, $policyPath, [System.Management.Automation.Language.NullString]::Value)
            }
            else { [IO.File]::Move($policyTemp, $policyPath) }
        }
        finally { if ([IO.File]::Exists($policyTemp)) { [IO.File]::Delete($policyTemp) } }
    }
    Write-InstallProgress -Percent 100 -Stage "安装完成" -Detail "预编译版本已激活并验证三处唯一版本快捷方式"
    $exitCode = 0
}
catch {
    $primaryError = $_.Exception.Message
    $restoreError = $null
    if ($activationStarted) {
        try {
            Restore-PreviousActivation
        }
        catch {
            $restoreError = $_.Exception.Message
        }
    }
    if ($null -ne $stagingPath -and (Test-Path -LiteralPath $stagingPath)) {
        Remove-Item -LiteralPath $stagingPath -Recurse -Force -ErrorAction SilentlyContinue
    }
    $report.status = "fail"
    $report.error  = if ($null -eq $restoreError) {
        $primaryError
    }
    else {
        "$primaryError | 自动恢复失败：$restoreError"
    }
    Write-JsonAtomic -Value $report -Path $reportPath
    Write-InstallLog -Level "ERROR" -Message $report.error
    $failedState = [ordered]@{
        schema_version = "2.3.0"
        updated_at     = (Get-Date).ToUniversalTime().ToString("o")
        status         = "fail"
        percent        = 100
        stage          = "安装失败"
        detail         = $report.error
        report         = $reportPath
        log            = $logPath
    }
    Write-JsonAtomic -Value $failedState -Path $statePath
    Write-Host "[FAIL] $($report.error)" -ForegroundColor Red
}
finally {
    Write-Progress -Activity "Picotoo Pet V2 Windows Desktop" -Completed
    if ($mutexOwned) { $installMutex.ReleaseMutex() }
    $installMutex.Dispose()
    if (-not $PreflightOnly -and
        -not $SuppressReportOpen -and
        (Test-Path -LiteralPath $reportPath)) {
        Start-Process -FilePath "notepad.exe" -ArgumentList @($reportPath)
    }
}

exit $exitCode
