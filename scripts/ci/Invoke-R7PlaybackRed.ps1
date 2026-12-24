# Synthetic test-only red: never installs or packages. Do not use on a workstation.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false
$repo = 'jerryjwres-hue/picotoopet-v2.0'
$branch = 'validation/r7-offline-editorial-player-20261224'
$ref = "refs/heads/$branch"
$workflow = "$repo/.github/workflows/windows-ui-preview-release.yml@$ref"
$sha = (git rev-parse HEAD).Trim()
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or $env:RUNNER_OS -cne 'Windows' -or
    $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or $env:GITHUB_REPOSITORY -cne $repo -or
    $env:GITHUB_REF -cne $ref -or $env:GITHUB_REF_NAME -cne $branch -or $env:GITHUB_WORKFLOW_REF -cne $workflow -or
    $env:GITHUB_SHA -cne $sha -or $env:GITHUB_WORKFLOW_SHA -cne $sha -or $env:PICOTOO_SOURCE_HEAD_SHA -cne $sha -or
    $env:PICOTOO_SOURCE_REF -cne $branch -or $env:GITHUB_HEAD_REF -or $sha -cnotmatch '^[0-9a-f]{40}$') {
    throw 'R7_RED_EXACT_MANUAL_REF_SHA_HOSTED_RUNNER_REQUIRED'
}
$parents = @(git cat-file -p HEAD | Select-String -Pattern '^parent ([0-9a-f]{40})$')
if ($parents.Count -ne 1 -or $parents[0].Matches[0].Groups[1].Value -cne '04d3e532c40d434a40fe2ae9fc53d2213f284aeb' -or
    (git rev-parse 'HEAD:windows/desktop/src').Trim() -cne '0722721cd2f3eebf208f14988bdb818bc7eec5b2' -or
    (git rev-parse 'HEAD:src').Trim() -cne '7f43e929dad43db2842694ae9547d8bd3e96b95c' -or
    (git rev-parse 'HEAD:contracts').Trim() -cne 'b13814015a3367d4c5aa30b7917aeeac275a9dfe') {
    throw 'R7_RED_REQUIRES_UNMODIFIED_R6_PRODUCT'
}
$locator = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs = & $locator -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ($LASTEXITCODE -ne 0 -or @($vs).Count -ne 1) { throw 'R7_RED_HOSTED_VS_REQUIRED' }
& (Join-Path $vs 'Common7\Tools\Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation
$expected = Join-Path $env:VCToolsInstallDir 'bin\Hostx64\x64'
foreach ($name in 'cl.exe','link.exe','dumpbin.exe') {
    $tool = (Get-Command $name -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    if ($tool -ine (Join-Path $expected $name)) { throw 'R7_RED_HOSTED_TOOL_PATH_MISMATCH' }
    $file = Get-Item -LiteralPath $tool
    $fileVersion = $file.VersionInfo.FileVersion
    $digest = (Get-FileHash -LiteralPath $tool -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Host "R7_HOSTED_TOOL=$name; VERSION=$fileVersion; SHA256=$digest"
}
Write-Host "R7_HOSTED_KIT=$($env:WindowsSDKVersion.TrimEnd('\')); TOOLSET=$($env:VCToolsVersion); ARCH=$env:VSCMD_ARG_TGT_ARCH; IMAGE=$env:ImageVersion"
$project = 'windows/desktop/tests/PicotooPet.Desktop.Core.SmokeTests/PicotooPet.Desktop.Core.SmokeTests.csproj'
Push-Location windows/desktop
try {
    if ((dotnet --version).Trim() -cne '10.0.302') { throw 'R7_RED_PINNED_DOTNET_REQUIRED' }
    dotnet build 'tests/PicotooPet.Desktop.Core.SmokeTests/PicotooPet.Desktop.Core.SmokeTests.csproj' -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'R7_RED_MANAGED_BUILD_FAILURE_NOT_EXPECTED_TEST' }
} finally { Pop-Location }
$managed = @(dotnet run --project $project --configuration Release --no-build -- --local-editorial-playback-ui-only 2>&1 | ForEach-Object { $_.ToString() })
$managedExit = $LASTEXITCODE
$managed | Write-Host
if ($managedExit -ne 1 -or @($managed | Where-Object { $_ -ceq 'PHASE2_CORE_SMOKE=FAIL | System.InvalidOperationException: LOCAL_EDITORIAL_PLAYBACK_UI_RED: offline player absent' }).Count -ne 1) {
    throw 'R7_RED_MANAGED_RESULT_INCONCLUSIVE'
}
$test = (Resolve-Path 'windows/desktop/tests/fixtures/local-editorial-playback/r7_local_editorial_media_contract_test.cpp').Path
$nativeDir = Join-Path $env:GITHUB_WORKSPACE 'windows/desktop/native/local-editorial-media'
$object = Join-Path $env:RUNNER_TEMP 'r7-red-synthetic-contract.obj'
$native = @(& (Join-Path $expected 'cl.exe') /nologo /c /std:c++17 /EHsc /MT "/I$nativeDir" "/Fo$object" $test 2>&1 | ForEach-Object { $_.ToString() })
$nativeExit = $LASTEXITCODE
$native | Write-Host
if ($nativeExit -eq 0 -or @($native | Where-Object { $_ -match '(?i)C1083.*local_editorial_media(?:_policy)?\.h' }).Count -ne 1) {
    throw 'R7_RED_NATIVE_RESULT_INCONCLUSIVE'
}
Write-Host 'R7_NATIVE_PRODUCT_CONTRACT_REQUIRED'
$package = @(python scripts/ci/r7_package_attestation_cases.py 2>&1 | ForEach-Object { $_.ToString() })
$packageExit = $LASTEXITCODE
$package | Write-Host
if ($packageExit -eq 0 -or @($package | Where-Object { $_ -ceq "ModuleNotFoundError: No module named 'r7_offline_package_attestation'" }).Count -ne 1) {
    throw 'R7_RED_PACKAGE_RESULT_INCONCLUSIVE'
}
throw 'R7_INTENTIONAL_TESTS_ONLY_RED: MANAGED_RUNTIME_SURFACE_ABSENT; NATIVE_ABI_ABSENT; PACKAGE_BINDING_ABSENT; NO_INSTALL'
