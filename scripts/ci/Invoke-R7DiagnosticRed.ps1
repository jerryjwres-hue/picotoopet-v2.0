# Exact tests-only red for the bounded playback failure snapshot. Never packages, installs or launches the GUI.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$repo='jerryjwres-hue/picotoopet-v2.0'
$branch='validation/r7-offline-diagnostic-red-20261224'
$ref="refs/heads/$branch"
$sha=(git rev-parse HEAD).Trim()
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
    $env:GITHUB_REPOSITORY -cne $repo -or $env:GITHUB_REF -cne $ref -or $env:GITHUB_REF_NAME -cne $branch -or
    $env:GITHUB_WORKFLOW_REF -cne "$repo/.github/workflows/windows-ui-preview-release.yml@$ref" -or
    $env:GITHUB_HEAD_REF -or $env:PICOTOO_SOURCE_REF -cne $branch -or $sha -cnotmatch '^[a-f0-9]{40}$' -or
    $env:GITHUB_SHA -cne $sha -or $env:GITHUB_WORKFLOW_SHA -cne $sha -or $env:PICOTOO_SOURCE_HEAD_SHA -cne $sha) {
    throw 'R7_DIAGNOSTIC_RED_EXACT_HOSTED_MANUAL_REF_REQUIRED'
}
$event=Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
if ($event.ref -cnotin @($branch,$ref) -or $event.repository.full_name -cne $repo -or
    $event.PSObject.Properties.Name -contains 'pull_request') { throw 'R7_DIAGNOSTIC_RED_WRONG_EVENT' }
$base='ad1c0ce16a691a9efc5d67ae890576bc1f92ecc6'
$parents=@(git cat-file -p HEAD | Select-String -Pattern '^parent ([a-f0-9]{40})$')
if ($parents.Count -ne 1 -or $parents[0].Matches[0].Groups[1].Value -cne $base) {
    throw 'R7_DIAGNOSTIC_RED_REQUIRES_UNMODIFIED_766_PRODUCT'
}
$managedTests='windows/desktop/tests/PicotooPet.Desktop.Core.SmokeTests'
$nativeTest='windows/desktop/tests/fixtures/local-editorial-playback/r7_local_editorial_media_contract_test.cpp'
$reviewed=@('.github/workflows/windows-ui-preview-release.yml','scripts/ci/Invoke-R7DiagnosticRed.ps1',"$managedTests/Program.cs","$managedTests/LocalEditorialPlaybackDiagnosticsSmokeTests.cs",$nativeTest)
$changed=@(git diff --name-only $base HEAD)
if ($changed.Count -ne $reviewed.Count -or @($changed|Where-Object {$_ -cnotin $reviewed}).Count -ne 0) {
    throw 'R7_DIAGNOSTIC_RED_REQUIRES_EXACT_TEST_FILES_ONLY'
}
foreach ($path in @('windows/desktop/src','windows/desktop/native/local-editorial-media','windows/desktop/release','src','contracts')) {
    if ((git rev-parse "HEAD:$path").Trim() -cne (git rev-parse "${base}:$path").Trim()) { throw 'R7_DIAGNOSTIC_RED_PRODUCT_DRIFT' }
}
git diff --quiet HEAD
if($LASTEXITCODE -ne 0){throw 'R7_DIAGNOSTIC_RED_DIRTY_CHECKOUT'}
$project='tests/PicotooPet.Desktop.Core.SmokeTests/PicotooPet.Desktop.Core.SmokeTests.csproj'
Push-Location windows/desktop
try {
    if ((dotnet --version).Trim() -cne '10.0.302') { throw 'R7_DIAGNOSTIC_RED_PINNED_DOTNET_REQUIRED' }
    dotnet build $project -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'R7_DIAGNOSTIC_RED_BUILD_FAILURE_NOT_EXPECTED_TEST' }
    $result=@(dotnet run --project $project --configuration Release --no-build -- --local-editorial-playback-diagnostics-only 2>&1 | ForEach-Object {$_.ToString()})
    $code=$LASTEXITCODE
    $result|Write-Host
    if ($code -ne 1 -or @($result | Where-Object {$_ -ceq 'PHASE2_CORE_SMOKE=FAIL | System.InvalidOperationException: LOCAL_EDITORIAL_PLAYBACK_DIAGNOSTICS_RED: failure snapshot absent'}).Count -ne 1) {
        throw 'R7_DIAGNOSTIC_RED_MANAGED_INCONCLUSIVE'
    }
} finally { Pop-Location }
# Precisely the previously pinned production compiler/SDK, for one test-only compilation; never link or run.
if ($env:CL -or $env:_CL_ -or $env:LINK -or $env:_LINK_) { throw 'R7_UNEXPECTED_COMPILER_OR_LINKER_OPTIONS' }
$vswhere=Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vs=@(& $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath)
if ($LASTEXITCODE -ne 0 -or $vs.Count -ne 1) { throw 'R7_HOSTED_VS_REQUIRED' }
& (Join-Path $vs[0] 'Common7\Tools\Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation | Out-Host
if ($env:VCToolsVersion -cne '14.52.37025' -or $env:WindowsSDKVersion.TrimEnd('\') -cne '10.0.26100.0' -or
    $env:VSCMD_ARG_TGT_ARCH -cne 'x64' -or $env:VSCMD_ARG_HOST_ARCH -cne 'x64') { throw 'R7_HOSTED_TOOLSET_OR_SDK_DRIFT' }
$vc=Join-Path $vs[0] 'VC\Tools\MSVC\14.52.37025'
$kit=Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10'
if ($env:VCToolsInstallDir.TrimEnd('\') -ine $vc -or $env:WindowsSdkDir.TrimEnd('\') -ine $kit) {
    throw 'R7_HOSTED_SDK_OR_VC_LOCATION_DRIFT'
}
# Never compile/source-link against arbitrary inherited include/lib paths.
$headersRoot=Join-Path $kit 'Include\10.0.26100.0'
$libRoot=Join-Path $kit 'Lib\10.0.26100.0'
$includes=@((Join-Path $vc 'include'),(Join-Path $headersRoot 'ucrt'),(Join-Path $headersRoot 'um'),
    (Join-Path $headersRoot 'shared'),(Join-Path $headersRoot 'winrt'))
$libraries=@((Join-Path $vc 'lib\x64'),(Join-Path $libRoot 'ucrt\x64'),(Join-Path $libRoot 'um\x64'))
foreach ($dir in ($includes+$libraries)) { if (!(Test-Path -LiteralPath $dir -PathType Container)) { throw 'R7_FIXED_SDK_DIRECTORY_MISSING' } }
$env:INCLUDE=($includes -join ';'); $env:LIB=($libraries -join ';'); $env:LIBPATH=$env:LIB
$toolroot=Join-Path $vc 'bin\Hostx64\x64'
$tools=@{
    'cl.exe'=@('19.52.37032.0','d8c46a127d398eba987caecda686ec54f8563774535d364a784aaffac7daadee');
    'link.exe'=@('14.52.37032.0','5aaf9365fabd86eb2a7f3fccd85c835e1453c462a93d44270058ba583414c276');
    'dumpbin.exe'=@('14.52.37032.0','91fb8a48a31959b2e27a605615fe20a1fac1293a43d2aa5385a190e02363b4da')
}
foreach ($name in $tools.Keys) {
    $exe=(Get-Command $name -CommandType Application | Select-Object -First 1).Source
    if ($exe -ine (Join-Path $toolroot $name) -or (Get-Item $exe).VersionInfo.FileVersion -cne $tools[$name][0] -or
        (Get-FileHash $exe -Algorithm SHA256).Hash.ToLowerInvariant() -cne $tools[$name][1]) { throw "R7_TOOL_DRIFT: $name" }
}
$source=(Resolve-Path 'windows/desktop/native/local-editorial-media').Path
$test=(Resolve-Path $nativeTest).Path
$object=Join-Path $env:RUNNER_TEMP "r7-diagnostic-red-$env:GITHUB_RUN_ID-$env:GITHUB_RUN_ATTEMPT.obj"
if (Test-Path -LiteralPath $object) {throw 'R7_DIAGNOSTIC_RED_OBJECT_MUST_BE_FRESH'}
$compiler=Join-Path $toolroot 'cl.exe'
$output=@(& $compiler /nologo /c /std:c++17 /EHsc /MT /W4 /WX /O2 /GS /guard:cf /utf-8 /DUNICODE /D_UNICODE "/I$source" "/Fo$object" $test 2>&1 | ForEach-Object {$_.ToString()})
$code=$LASTEXITCODE
$output | Write-Host
if ($code -eq 0 -or @($output | Where-Object { $_ -cmatch 'error C[0-9]+:.*\b(R7FailureSnapshot|R7GetFailureSnapshot)\b' }).Count -lt 1 -or
    (Test-Path -LiteralPath $object)) { throw 'R7_DIAGNOSTIC_RED_NATIVE_INCONCLUSIVE' }
Write-Host 'R7_NATIVE_FAILURE_SNAPSHOT_REQUIRED'
throw 'R7_DIAGNOSTIC_INTENTIONAL_TESTS_ONLY_RED: EXACT_MANAGED_AND_NATIVE_SNAPSHOT_ABSENT; NO_MEDIA; NO_APP; NO_PACKAGE; NO_INSTALL'
