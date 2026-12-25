# Phase 2 Windows 原生发布构建器；仅在 Windows CI 或受控构建机运行。
[CmdletBinding()]
param(
    [string]$OutputRoot = "",
    [string]$Version = "",
    [string]$VersionLabel = "",
    [string]$ProductVersion = "",
    [ValidateSet("Full", "UiPreview")]
    [string]$ValidationScope = "Full"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$ProgressPreference    = "SilentlyContinue"
$env:DOTNET_CLI_TELEMETRY_OPTOUT       = "1"
$env:DOTNET_NOLOGO                     = "1"
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = "1"

function ConvertTo-NativeArgument {
    param([Parameter(Mandatory)][string]$Value)

    if ($Value -notmatch '[\s"]') { return $Value }
    return '"' + ($Value -replace '"', '\\"') + '"'
}

function Invoke-NativeCommand {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [Parameter(Mandatory)][string[]]$Arguments,
        [string]$WorkingDirectory = "",
        [int]$TimeoutSeconds = 900,
        [switch]$CaptureOutput
    )

    $argumentLine = ($Arguments | ForEach-Object {
        ConvertTo-NativeArgument -Value $_
    }) -join ' '

    $startInfo                        = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName               = $FilePath
    $startInfo.Arguments              = $argumentLine
    if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
        # global.json is resolved from the child process working directory, not the caller's CWD.
        $startInfo.WorkingDirectory = $WorkingDirectory
    }
    $startInfo.UseShellExecute        = $false
    $startInfo.CreateNoWindow         = $true
    # 编译/发布默认继承 CI 控制台句柄，避免 SmokeTests 子进程继承匿名管道后使 ReadToEndAsync 永不结束。
    # --version 与直接执行测试 DLL 时才启用带截止时间的管道捕获。
    $startInfo.RedirectStandardOutput = [bool]$CaptureOutput
    $startInfo.RedirectStandardError  = [bool]$CaptureOutput

    $process           = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    try {
        if (-not $process.Start()) {
            throw "无法启动原生命令：$FilePath"
        }
        $stdout     = ""
        $stderr     = ""
        $stdoutTask = $null
        $stderrTask = $null
        if ($CaptureOutput) {
            $stdoutTask = $process.StandardOutput.ReadToEndAsync()
            $stderrTask = $process.StandardError.ReadToEndAsync()
        }

        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            try { $process.Kill() } catch { }
            # 不做无限期 WaitForExit；遗留的 GUI 测试子进程不得挂住整个发布任务。
            throw "原生命令超时（$TimeoutSeconds 秒）：$FilePath"
        }
        $process.Refresh()

        if ($CaptureOutput) {
            # 捕获模式也必须有独立的管道关闭期限；绝不使用无界 GetResult。
            if (-not $stdoutTask.Wait(5000) -or -not $stderrTask.Wait(5000)) {
                throw "原生命令输出流未关闭（可能存在继承句柄的子进程）：$FilePath"
            }
            $stdout = $stdoutTask.GetAwaiter().GetResult()
            $stderr = $stderrTask.GetAwaiter().GetResult()
            if (-not [string]::IsNullOrWhiteSpace($stdout)) {
                Write-Host $stdout.TrimEnd()
            }
            if (-not [string]::IsNullOrWhiteSpace($stderr)) {
                Write-Host $stderr.TrimEnd()
            }
        }

        $exitCode = [int]$process.ExitCode
        if ($exitCode -ne 0) {
            # 未捕获模式的完整 stdout/stderr 已直接进入原生 GitHub Actions 日志。
            $tail = (($stderr + "`n" + $stdout) -split "`r?`n" |
                Select-Object -Last 80) -join "`n"
            throw "原生命令失败（退出码 $exitCode）：$FilePath`n$tail"
        }

        return [pscustomobject]@{
            ExitCode = $exitCode
            StdOut   = $stdout
            StdErr   = $stderr
        }
    }
    finally {
        $process.Dispose()
    }
}

function Write-Utf8NoBom {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$Value
    )

    $encoding = [System.Text.UTF8Encoding]::new($false)
    [System.IO.File]::WriteAllText($Path, $Value, $encoding)
}

function Write-Json {
    param(
        [Parameter(Mandatory)]$Value,
        [Parameter(Mandatory)][string]$Path
    )

    Write-Utf8NoBom -Path $Path -Value ($Value | ConvertTo-Json -Depth 30)
}

function Copy-ReleaseFile {
    param(
        [Parameter(Mandatory)][string]$Source,
        [Parameter(Mandatory)][string]$Destination
    )

    if ([System.IO.Path]::GetExtension($Source).Equals(
            ".ps1",
            [System.StringComparison]::OrdinalIgnoreCase)) {
        $strictUtf8 = [System.Text.UTF8Encoding]::new($false, $true)
        $withBom    = [System.Text.UTF8Encoding]::new($true)
        $text       = [System.IO.File]::ReadAllText($Source, $strictUtf8)
        [System.IO.File]::WriteAllText($Destination, $text, $withBom)
        return
    }

    Copy-Item -LiteralPath $Source -Destination $Destination -Force
}

function Get-FileEntry {
    param(
        [Parameter(Mandatory)][string]$PayloadRoot,
        [Parameter(Mandatory)][string]$Path
    )

    $trimChars = [char[]]@(
        [System.IO.Path]::DirectorySeparatorChar,
        [System.IO.Path]::AltDirectorySeparatorChar
    )
    $payloadRootFull = [System.IO.Path]::GetFullPath($PayloadRoot).TrimEnd($trimChars)
    $pathFull        = [System.IO.Path]::GetFullPath($Path)
    $payloadPrefix   = $payloadRootFull + [System.IO.Path]::DirectorySeparatorChar
    if (-not $pathFull.StartsWith(
            $payloadPrefix,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "发布文件越过 payload 根目录：$pathFull"
    }

    $relative = $pathFull.Substring($payloadPrefix.Length) -replace '\\', '/'
    return [ordered]@{
        path       = $relative
        sha256     = (Get-FileHash -LiteralPath $pathFull -Algorithm SHA256).Hash.ToLowerInvariant()
        size_bytes = (Get-Item -LiteralPath $pathFull).Length
    }
}

$desktopRoot = Split-Path -Parent $PSScriptRoot
$repoRoot    = Split-Path -Parent (Split-Path -Parent $desktopRoot)
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $desktopRoot "artifacts\release"
}
elseif (-not [System.IO.Path]::IsPathRooted($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot $OutputRoot
}
$OutputRoot = [System.IO.Path]::GetFullPath($OutputRoot)

$canonicalProductVersionFile = Join-Path $repoRoot "src\picotoopet_core\product-version.txt"
if (-not (Test-Path -LiteralPath $canonicalProductVersionFile -PathType Leaf)) {
    throw "缺少唯一产品版本源：$canonicalProductVersionFile"
}
$canonicalProductVersion = [System.IO.File]::ReadAllText(
    $canonicalProductVersionFile,
    [System.Text.UTF8Encoding]::new($false, $true)).Trim()
if ($canonicalProductVersion -notmatch '^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$') {
    throw "唯一产品版本必须是四段数字：$canonicalProductVersion"
}
if ([string]::IsNullOrWhiteSpace($ProductVersion)) {
    $ProductVersion = $canonicalProductVersion
}
elseif ($ProductVersion -ne $canonicalProductVersion) {
    throw "ProductVersion 必须与唯一版本源一致：expected=$canonicalProductVersion actual=$ProductVersion"
}

if (-not [string]::IsNullOrWhiteSpace($Version) -and
    -not [string]::IsNullOrWhiteSpace($VersionLabel) -and
    $Version -ne $VersionLabel) {
    throw "Version 与 VersionLabel 同时指定时必须一致。"
}
if ([string]::IsNullOrWhiteSpace($Version) -and
    -not [string]::IsNullOrWhiteSpace($VersionLabel)) {
    $Version = $VersionLabel
}
if ([string]::IsNullOrWhiteSpace($Version)) {
    $runNumber = if ([string]::IsNullOrWhiteSpace($env:GITHUB_RUN_NUMBER)) {
        "local"
    }
    else {
        $env:GITHUB_RUN_NUMBER
    }
    $sourceHead = if ([string]::IsNullOrWhiteSpace($env:PICOTOO_SOURCE_HEAD_SHA)) {
        if ([string]::IsNullOrWhiteSpace($env:GITHUB_SHA)) { "nogit" } else { $env:GITHUB_SHA }
    }
    else {
        $env:PICOTOO_SOURCE_HEAD_SHA
    }
    $commit = if ($sourceHead -eq "nogit") { "nogit" } else { $sourceHead.Substring(0, 12) }
    $Version = "2.3.0-slice-d-diagnostic-$runNumber-$commit"
}
if ($Version -notmatch '^[A-Za-z0-9._-]+$') {
    throw "版本号只允许字母、数字、点、下划线和连字符。"
}

# R7 present in this source tree must never silently ship without its bound native library.
$r7 = $null
$r7PublishProperties = @()
if ($env:GITHUB_REF -cin @('refs/heads/validation/r7-offline-editorial-player-20261224','refs/heads/validation/r8-offline-editorial-project-worklist-20261224','refs/heads/validation/r9-prepared-director-integrated-candidate-20261225') -or
    (Test-Path -LiteralPath (Join-Path $desktopRoot 'native\local-editorial-media'))) {
    if ($ValidationScope -cne 'UiPreview') { throw 'R7_REVIEWED_UI_PREVIEW_ONLY' }
    & (Join-Path $repoRoot 'scripts\ci\Assert-R7HostedCheckout.ps1')
    # The earlier official native step must have run once in this exact clean attempt.
    $r7Root = Join-Path $env:RUNNER_TEMP "r7-official-media-$env:GITHUB_RUN_ID-$env:GITHUB_RUN_ATTEMPT"
    $receipt = Join-Path $r7Root 'receipt.json'
    $record = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json
    if ($record.source_head -cne $env:GITHUB_SHA -or $record.run -cne $env:GITHUB_RUN_ID -or
        $record.attempt -cne $env:GITHUB_RUN_ATTEMPT -or $record.abi -ne 1 -or
        $record.path -cne 'media-native/PicotooPet.LocalEditorialMedia.v1.dll' -or $record.sha256 -cnotmatch '^[a-f0-9]{64}$' -or
        [long]$record.size_bytes -le 0 -or [long]$record.size_bytes -gt 8MB) { throw 'R7_COMPILER_BINDING_REQUIRED' }
    $nativeFile=Join-Path $r7Root 'PicotooPet.LocalEditorialMedia.v1.dll'
    if (!(Test-Path -LiteralPath $nativeFile -PathType Leaf) -or (Get-Item -LiteralPath $nativeFile).Length -ne [long]$record.size_bytes -or
        (Get-FileHash -LiteralPath $nativeFile -Algorithm SHA256).Hash.ToLowerInvariant() -cne $record.sha256) { throw 'R7_NATIVE_CHANGED_BEFORE_PUBLISH' }
    $r7 = [PSCustomObject]@{Dll=$nativeFile; Receipt=$receipt; Sha=$record.sha256; Bytes=[long]$record.size_bytes}
}
$dotnet     = (Get-Command "dotnet.exe" -ErrorAction Stop).Source
$sdkVersion = (Invoke-NativeCommand -FilePath $dotnet -Arguments @("--version") -WorkingDirectory $desktopRoot -CaptureOutput).StdOut.Trim()
if ($sdkVersion -ne "10.0.302") {
    throw "Windows 发布必须使用 .NET SDK 10.0.302，实际为 $sdkVersion。"
}

$solution     = Join-Path $desktopRoot "PicotooPet.Desktop.sln"
$smokeProject = Join-Path $desktopRoot "tests\PicotooPet.Desktop.Core.SmokeTests\PicotooPet.Desktop.Core.SmokeTests.csproj"
$appProject   = Join-Path $desktopRoot "src\PicotooPet.Desktop\PicotooPet.Desktop.csproj"
$diagProject  = Join-Path $desktopRoot "tools\PicotooPet.Desktop.Diagnostics\PicotooPet.Desktop.Diagnostics.csproj"
$workRoot     = Join-Path $OutputRoot "work"
$payloadRoot  = Join-Path $workRoot "payload"
$appOutput    = $payloadRoot
$diagOutput   = Join-Path $payloadRoot "tools\diagnostics"
$packageName  = "PicotooPet-Phase2-Windows-Prebuilt-$ProductVersion-$Version"
$packageRoot  = Join-Path $workRoot $packageName
$zipPath      = Join-Path $OutputRoot "$packageName.zip"
$shaPath      = "$zipPath.sha256.txt"
$reportPath   = Join-Path $OutputRoot "windows-build-report.json"
$selfTestPath = Join-Path $workRoot "desktop-self-test.json"

if (Test-Path -LiteralPath $OutputRoot) {
    Remove-Item -LiteralPath $OutputRoot -Recurse -Force
}
New-Item -ItemType Directory -Path $appOutput, $diagOutput, $packageRoot -Force | Out-Null
if ($null -ne $r7) {
    # Generate only fixed metadata in the fresh managed work root: never consume a native-stage MSBuild script.
    $props = Join-Path $workRoot 'r7-entry-metadata.targets'
    $xml='<Project><ItemGroup Condition="' + "'`$(MSBuildProjectName)' == 'PicotooPet.Desktop'" + '">'
    $xml += '<AssemblyMetadata Include="LocalEditorialNativeSha256" Value="' + $r7.Sha + '" />'
    $xml += '<AssemblyMetadata Include="LocalEditorialNativeByteCount" Value="' + $r7.Bytes.ToString([Globalization.CultureInfo]::InvariantCulture) + '" /></ItemGroup></Project>'
    [IO.File]::WriteAllText($props,$xml,[Text.UTF8Encoding]::new($false))
    $r7PublishProperties = @("-p:CustomAfterMicrosoftCommonTargets=$props")
}

Invoke-NativeCommand -FilePath $dotnet -Arguments @(
    "restore", $solution, "--nologo"
) -WorkingDirectory $desktopRoot | Out-Null
Invoke-NativeCommand -FilePath $dotnet -Arguments @(
    "build", $solution, "--configuration", "Release", "--no-restore", "--nologo",
    "-p:ContinuousIntegrationBuild=true"
) -WorkingDirectory $desktopRoot | Out-Null

Invoke-NativeCommand -FilePath $dotnet -Arguments @(
    "restore", $appProject, "--runtime", "win-x64", "--nologo",
    "-p:PublishReadyToRun=true"
) -WorkingDirectory $desktopRoot | Out-Null
Invoke-NativeCommand -FilePath $dotnet -Arguments @(
    "restore", $diagProject, "--runtime", "win-x64", "--nologo",
    "-p:PublishReadyToRun=true"
) -WorkingDirectory $desktopRoot | Out-Null
Invoke-NativeCommand -FilePath $dotnet -Arguments (@(
    "publish", $appProject, "--configuration", "Release", "--runtime", "win-x64",
    "--self-contained", "true", "--output", $appOutput, "--no-restore",
    "-p:PublishSingleFile=true", "-p:PublishReadyToRun=true",
    "-p:PublishReadyToRunShowWarnings=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:PublishTrimmed=false",
    "-p:DebugType=None", "-p:DebugSymbols=false", "-p:ContinuousIntegrationBuild=true"
) + $r7PublishProperties) -WorkingDirectory $desktopRoot | Out-Null
if ($null -ne $r7) {
    $nativeFolder = Join-Path $payloadRoot 'media-native'
    if (Test-Path -LiteralPath $nativeFolder) { throw 'R7_UNEXPECTED_NATIVE_OUTPUT' }
    New-Item -ItemType Directory -Path $nativeFolder | Out-Null
    $pinnedLeaf = Join-Path $nativeFolder 'PicotooPet.LocalEditorialMedia.v1.dll'
    Copy-Item -LiteralPath $r7.Dll -Destination $pinnedLeaf
    if ((Get-FileHash -LiteralPath $pinnedLeaf -Algorithm SHA256).Hash.ToLowerInvariant() -cne $r7.Sha -or
        (Get-Item -LiteralPath $pinnedLeaf).Length -ne $r7.Bytes) { throw 'R7_NATIVE_STAGE_BINDING_INVALID' }
    Copy-Item -LiteralPath $r7.Receipt -Destination (Join-Path $OutputRoot 'r7-native-build-receipt.json')
}
Invoke-NativeCommand -FilePath $dotnet -Arguments @(
    "publish", $diagProject, "--configuration", "Release", "--runtime", "win-x64",
    "--self-contained", "true", "--output", $diagOutput, "--no-restore",
    "-p:PublishSingleFile=true", "-p:PublishReadyToRun=true",
    "-p:PublishReadyToRunShowWarnings=true",
    "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:PublishTrimmed=false",
    "-p:DebugType=None", "-p:DebugSymbols=false", "-p:ContinuousIntegrationBuild=true"
) -WorkingDirectory $desktopRoot | Out-Null

# Smoke scope -----------------------------------------------------------------
# 编译已经完成。直接运行编译产物 DLL（dotnet host 就是测试进程），避免 dotnet run
# 启动 WPF GUI apphost 后提前返回，导致测试仍在执行而发布报告已经宣称 PASS。
$smokeDll = Join-Path $desktopRoot "tests\PicotooPet.Desktop.Core.SmokeTests\bin\Release\net10.0-windows10.0.19041.0\PicotooPet.Desktop.Core.SmokeTests.dll"
if (-not (Test-Path -LiteralPath $smokeDll -PathType Leaf)) { throw "P0_RELEASE_SMOKE_DLL_MISSING" }
$smokeArguments = @($smokeDll)
$smokeMarker = "PHASE2_CORE_SMOKE=PASS"
if ($ValidationScope -eq "UiPreview") {
    $smokeArguments += "--ui-interaction-only"
    $smokeMarker = "PHASE23_UI_INTERACTION_SMOKE=PASS"
}
# 仅捕获直接运行的测试进程输出；同时验证真实退出码和明确 PASS 标记。
$smokeResult = Invoke-NativeCommand -FilePath $dotnet -Arguments $smokeArguments -WorkingDirectory $desktopRoot -CaptureOutput -TimeoutSeconds 180
if (-not ($smokeResult.StdOut -split "\r?\n" | Where-Object { $_ -ceq $smokeMarker })) {
    throw "P0_RELEASE_SMOKE_COMPLETION_MARKER_MISSING: $smokeMarker"
}
if ($ValidationScope -eq "Full") {
    # 桌宠保持独立手动完整发行门禁；同样要求真实测试结果，不缩减旧测试范围。
    $petResult = Invoke-NativeCommand -FilePath $dotnet -Arguments @(
        $smokeDll, "--desktop-pet-acceptance-only"
    ) -WorkingDirectory $desktopRoot -CaptureOutput -TimeoutSeconds 180
    if (-not ($petResult.StdOut -split "\r?\n" | Where-Object { $_ -ceq "OPTIONAL_DESKTOP_PET_ACCEPTANCE=PASS" })) {
        throw "OPTIONAL_DESKTOP_PET_COMPLETION_MARKER_MISSING"
    }
}

$appExecutable  = Join-Path $payloadRoot "Picotoo Pet AI.exe"
$diagExecutable = Join-Path $diagOutput "PicotooPet.Desktop.Diagnostics.exe"
$publishedProductVersionFile = Join-Path $payloadRoot "product-version.txt"
if (-not (Test-Path -LiteralPath $appExecutable -PathType Leaf)) {
    throw "发布结果缺少 Picotoo Pet AI.exe。"
}
if (-not (Test-Path -LiteralPath $diagExecutable -PathType Leaf)) {
    throw "发布结果缺少诊断工具。"
}
if (-not (Test-Path -LiteralPath $publishedProductVersionFile -PathType Leaf)) {
    throw "发布结果缺少 product-version.txt。"
}
$publishedProductVersion = [System.IO.File]::ReadAllText(
    $publishedProductVersionFile,
    [System.Text.UTF8Encoding]::new($false, $true)).Trim()
if ($publishedProductVersion -ne $ProductVersion) {
    throw "发布输出产品版本不一致：expected=$ProductVersion actual=$publishedProductVersion"
}

Invoke-NativeCommand -FilePath $appExecutable -Arguments @(
    "--self-test", "--self-test-output", $selfTestPath
) -TimeoutSeconds 60 | Out-Null
Invoke-NativeCommand -FilePath $diagExecutable -Arguments @("--self-test") -TimeoutSeconds 30 | Out-Null
# 即使诊断 EXE 直接运行也不得从 Credential Manager 向 LAN HTTP 发送 Bearer。
Invoke-NativeCommand -FilePath $diagExecutable -Arguments @("--endpoint-policy-self-test") -TimeoutSeconds 30 | Out-Null

if ($ValidationScope -eq "UiPreview") {
    # 使用 #298/#308 已审查的系统 OpenSSH 入口，发布到当前版本 payload。
    # 文件纳入 release-manifest SHA；只复制且执行无联网自检，不自动建立 SSH。
    $connectionOutput = Join-Path $payloadRoot "tools\connection"
    New-Item -ItemType Directory -Path $connectionOutput -Force | Out-Null
    foreach ($name in @("CONNECT_MAC_SECURE.vbs", "Start-SecureMacTunnel.ps1")) {
        Copy-ReleaseFile `
            -Source (Join-Path $desktopRoot "release\$name") `
            -Destination (Join-Path $connectionOutput $name)
    }
    $powershell51 = Join-Path $env:WINDIR "System32\WindowsPowerShell\v1.0\powershell.exe"
    Invoke-NativeCommand -FilePath $powershell51 -Arguments @(
        "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
        "-File", (Join-Path $connectionOutput "Start-SecureMacTunnel.ps1"), "-SelfTest"
    ) -TimeoutSeconds 30 | Out-Null
}
if (-not (Test-Path -LiteralPath $selfTestPath -PathType Leaf)) {
    throw "桌面自检没有生成报告。"
}
$selfTest = Get-Content -LiteralPath $selfTestPath -Raw | ConvertFrom-Json
if ([string]$selfTest.status -ne "pass") {
    throw "桌面自检报告不是 pass。"
}
if ([string]$selfTest.product_version -ne $ProductVersion -or
    [string]$selfTest.checks.product_version_surfaces -ne "pass") {
    throw "桌面自检产品版本文案不一致。"
}

$files = @(
    Get-ChildItem -LiteralPath $payloadRoot -File -Recurse |
    Sort-Object FullName |
    ForEach-Object { Get-FileEntry -PayloadRoot $payloadRoot -Path $_.FullName }
)
$buildCommit = if ([string]::IsNullOrWhiteSpace($env:GITHUB_SHA)) {
    $null
}
else {
    $env:GITHUB_SHA
}
$sourceHead = if ([string]::IsNullOrWhiteSpace($env:PICOTOO_SOURCE_HEAD_SHA)) {
    $buildCommit
}
else {
    $env:PICOTOO_SOURCE_HEAD_SHA
}
$sourceRef = if ([string]::IsNullOrWhiteSpace($env:PICOTOO_SOURCE_REF)) {
    if ([string]::IsNullOrWhiteSpace($env:GITHUB_REF_NAME)) { $null } else { $env:GITHUB_REF_NAME }
}
else {
    $env:PICOTOO_SOURCE_REF
}

# Validation metadata ---------------------------------------------------------
$validationScopeText = if ($ValidationScope -eq "UiPreview") {
    "windows-ui-preview"
}
else {
    "full-release"
}
$fullRelease = $ValidationScope -eq "Full"
$signatureNote = if ($fullRelease) {
    "原生 Windows CI 内部验收包；公开发布前仍需代码签名。"
}
else {
    "Windows UI 验收安装包；已通过 UI-only 原生 Smoke 与安装生命周期，不是最终整合正式包。"
}

$workflowRefAllowed = (
    -not [string]::IsNullOrWhiteSpace($env:GITHUB_WORKFLOW_REF) -and
    (
        $env:GITHUB_WORKFLOW_REF.StartsWith(
            "jerryjwres-hue/picotoopet-v2.0/.github/workflows/windows-control-center-ci.yml@",
            [System.StringComparison]::OrdinalIgnoreCase) -or
        $env:GITHUB_WORKFLOW_REF.StartsWith(
            "jerryjwres-hue/picotoopet-v2.0/.github/workflows/windows-phase2-release.yml@",
            [System.StringComparison]::OrdinalIgnoreCase) -or
        $env:GITHUB_WORKFLOW_REF.StartsWith(
            "jerryjwres-hue/picotoopet-v2.0/.github/workflows/research-windows-final-release.yml@",
            [System.StringComparison]::OrdinalIgnoreCase) -or
        $env:GITHUB_WORKFLOW_REF.StartsWith(
            "jerryjwres-hue/picotoopet-v2.0/.github/workflows/windows-ui-preview-release.yml@",
            [System.StringComparison]::OrdinalIgnoreCase)
    )
)
$nativeCiVerified = (
    -not [string]::IsNullOrWhiteSpace($env:CI) -and
    $env:CI.Equals("true", [System.StringComparison]::OrdinalIgnoreCase) -and
    -not [string]::IsNullOrWhiteSpace($env:GITHUB_ACTIONS) -and
    $env:GITHUB_ACTIONS.Equals("true", [System.StringComparison]::OrdinalIgnoreCase) -and
    -not [string]::IsNullOrWhiteSpace($env:RUNNER_OS) -and
    $env:RUNNER_OS.Equals("Windows", [System.StringComparison]::OrdinalIgnoreCase) -and
    -not [string]::IsNullOrWhiteSpace($env:GITHUB_REPOSITORY) -and
    $env:GITHUB_REPOSITORY.Equals(
        "jerryjwres-hue/picotoopet-v2.0",
        [System.StringComparison]::OrdinalIgnoreCase) -and
    -not [string]::IsNullOrWhiteSpace($env:GITHUB_RUN_ID) -and
    -not [string]::IsNullOrWhiteSpace($env:GITHUB_RUN_ATTEMPT) -and
    $workflowRefAllowed
)
$manifest = [ordered]@{
    schema_version       = "2.3.0"
    release_type         = "prebuilt"
    version              = $Version
    product_version      = $ProductVersion
    target               = "win-x64"
    sdk_version          = $sdkVersion
    validation_scope      = $validationScopeText
    full_release         = $fullRelease
    # 新版影视预览经过原生 P0 三镜头/HOLD 测试；历史包缺少此标记即视为未知 Worker。
    p0_hold_aware        = ($ValidationScope -eq "UiPreview")
    secure_tunnel_package = ($ValidationScope -eq "UiPreview")
    built_at             = (Get-Date).ToUniversalTime().ToString("o")
    commit               = $buildCommit
    build_commit         = $buildCommit
    source_head          = $sourceHead
    source_ref           = $sourceRef
    github_repository    = $env:GITHUB_REPOSITORY
    github_run_id        = $env:GITHUB_RUN_ID
    github_run_attempt   = $env:GITHUB_RUN_ATTEMPT
    github_workflow_ref  = $env:GITHUB_WORKFLOW_REF
    native_ci_verified   = $nativeCiVerified
    user_install_allowed = $nativeCiVerified
    signature            = [ordered]@{
        status = "unsigned-ci"
        note   = $signatureNote
    }
    files                = $files
}
$manifestPath = Join-Path $workRoot "release-manifest.json"
Write-Json -Value $manifest -Path $manifestPath

Copy-Item -LiteralPath $payloadRoot -Destination (Join-Path $packageRoot "payload") -Recurse -Force
Copy-Item -LiteralPath $manifestPath -Destination (Join-Path $packageRoot "release-manifest.json") -Force
$releaseFiles = @(
    "Phase2Prebuilt.Common.ps1",
    "INSTALL_PHASE2_WINDOWS.vbs",
    "Install-Phase2Prebuilt.ps1",
    "VERIFY_PHASE2_WINDOWS.vbs",
    "Verify-Phase2Prebuilt.ps1",
    "ROLLBACK_PHASE2_WINDOWS.vbs",
    "Rollback-Phase2Prebuilt.ps1",
    "README_INSTALL_CN.txt"
)
foreach ($file in $releaseFiles) {
    Copy-ReleaseFile `
        -Source (Join-Path $desktopRoot "release\$file") `
        -Destination (Join-Path $packageRoot $file)
}
if ($ValidationScope -eq "UiPreview") {
    # Scope-specific operator bootstrap. Never alter the formal Full release package.
    $prepSource = Join-Path $desktopRoot "scripts\\Prepare-P0ThreeShotHold.ps1"
    Copy-ReleaseFile -Source $prepSource -Destination (Join-Path $packageRoot "Prepare-P0ThreeShotHold.ps1")
    $retrySource = Join-Path $desktopRoot "scripts\\Approve-P0LostPromptAttempt2.ps1"
    Copy-ReleaseFile -Source $retrySource -Destination (Join-Path $packageRoot "Approve-P0LostPromptAttempt2.ps1")
    $readmePath = Join-Path $packageRoot "README_INSTALL_CN.txt"
    $generic = [IO.File]::ReadAllText($readmePath, [Text.UTF8Encoding]::new($false))
    $p0Guide = @'
P0 #91 严格三镜头开发预览 — 首次安装前必读（不是正式 Release）

【停止】本包安装器会做应用激活健康检查，绝不可先双击 INSTALL_PHASE2_WINDOWS.vbs。
① 请先确认 Windows 供电安全，当前账户的 GUI/后台 Worker 全部已正常退出；
   如果旧版本可能开机自启或已经有 GPU Job 运行，不可强杀或盲目安装，先由总控确认恢复方案。
② 在解压出的同一个目录以将来运行 GUI 的同一个 Windows 账户执行：
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\\Prepare-P0ThreeShotHold.ps1
   仅运行已核验来源和 SHA 的本包脚本。必须看见 P0_HOLD_PREPARED=PASS; ARMED=PASS。
③ 在同一账户确认 %LOCALAPPDATA%\\PicotooPetV2\\MediaWorker\\v1\\ 下同时存在
   three-shot-acceptance.json（schema_version=1.0 / mode=hold）和 three-shot-acceptance.json.armed。
   缺任一项：STOP，不可安装/启动 GUI/Worker。
④ 然后才能运行 INSTALL_PHASE2_WINDOWS.vbs。UiPreview 安装器会再次核验 HOLD + .armed，
   安装成功后，开始菜单的“Picotoo Pet Secure Connect”（安全连接）需要用户主动点击，仅创建安全 SSH 隧道，
   首次要求预先验证 known_hosts、公钥认证及 Mac Remote Login；不自动启动 GPU/Worker。
   缺失则拒绝安装激活。安装器不会替你授权模型推理或 Comfy GPU POST。
⑤ 保持 HOLD：只读审核 Mac Core 认证、唯一 Production Job、exactly 3 T2V Task、冻结 Plan Digest。
   仅在另行确认电路/设备安全并得到用户明确 GPU 授权后，才设置对该 Job 的 ALLOW。
   重启丢失历史的 attempt2 不是自动重试；只在专属受控恢复包/原生 CI PASS、\n   操作员与设备所有人再次明确授权后，使用同目录 Approve-P0LostPromptAttempt2.ps1。\n⑥ 结束后回到 HOLD；不要删除 .armed。旧版本回滚是否遵守门禁未知，禁止自动恢复旧版本
   并启动 Worker，须由总控单独核实。正式 Release 仍受 Maotai 真实资产门禁阻塞。

===== 通用安装说明（仅在上述 P0 安全步骤全部完成后阅读）=====
'@
    Write-Utf8NoBom -Path $readmePath -Value ($p0Guide + [Environment]::NewLine + $generic)
}

Compress-Archive -LiteralPath $packageRoot -DestinationPath $zipPath -CompressionLevel Optimal
$zipSha = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Utf8NoBom -Path $shaPath -Value "$zipSha  $([System.IO.Path]::GetFileName($zipPath))`n"

$report = [ordered]@{
    schema_version       = "2.3.0"
    generated_at         = (Get-Date).ToUniversalTime().ToString("o")
    status               = "pass"
    native_smoke_marker  = $smokeMarker
    native_smoke_exit    = [int]$smokeResult.ExitCode
    version              = $Version
    product_version      = $ProductVersion
    sdk_version          = $sdkVersion
    runner               = [Environment]::OSVersion.VersionString
    target               = "win-x64"
    validation_scope      = $validationScopeText
    full_release         = $fullRelease
    package              = $zipPath
    package_sha256       = $zipSha
    file_count           = $files.Count
    native_ci_verified   = $nativeCiVerified
    user_install_allowed = $nativeCiVerified
    source_head          = $sourceHead
    source_ref           = $sourceRef
    build_commit         = $buildCommit
    github_repository    = $env:GITHUB_REPOSITORY
    github_run_id        = $env:GITHUB_RUN_ID
    github_run_attempt   = $env:GITHUB_RUN_ATTEMPT
    github_workflow_ref  = $env:GITHUB_WORKFLOW_REF
    self_test            = $selfTest
}
Write-Json -Value $report -Path $reportPath
Write-Host "PHASE2_WINDOWS_RELEASE_BUILD=PASS"
Write-Host "PRODUCT_VERSION=$ProductVersion"
Write-Host "VALIDATION_SCOPE=$ValidationScope"
Write-Host "PACKAGE=$zipPath"
Write-Host "SHA256=$zipSha"