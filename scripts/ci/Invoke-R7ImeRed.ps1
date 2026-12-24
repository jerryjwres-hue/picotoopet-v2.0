# Exact tests-only red for the offline input-method startup policy. Never packages, installs or launches the GUI.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$repo='jerryjwres-hue/picotoopet-v2.0'
$branch='validation/r7-offline-ime-red-20261224'
$ref="refs/heads/$branch"
$sha=(git rev-parse HEAD).Trim()
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
    $env:GITHUB_REPOSITORY -cne $repo -or $env:GITHUB_REF -cne $ref -or $env:GITHUB_REF_NAME -cne $branch -or
    $env:GITHUB_WORKFLOW_REF -cne "$repo/.github/workflows/windows-ui-preview-release.yml@$ref" -or
    $env:GITHUB_HEAD_REF -or $env:PICOTOO_SOURCE_REF -cne $branch -or $sha -cnotmatch '^[a-f0-9]{40}$' -or
    $env:GITHUB_SHA -cne $sha -or $env:GITHUB_WORKFLOW_SHA -cne $sha -or $env:PICOTOO_SOURCE_HEAD_SHA -cne $sha) {
    throw 'R7_IME_RED_EXACT_HOSTED_MANUAL_REF_REQUIRED'
}
$event=Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
if ($event.ref -cnotin @($branch,$ref) -or $event.repository.full_name -cne $repo -or
    $event.PSObject.Properties.Name -contains 'pull_request') { throw 'R7_IME_RED_WRONG_EVENT' }
$base='5002bd3a4c17855b5731c9cb7f260a118681f16d'
$parents=@(git cat-file -p HEAD | Select-String -Pattern '^parent ([a-f0-9]{40})$')
if ($parents.Count -ne 1 -or $parents[0].Matches[0].Groups[1].Value -cne $base) {
    throw 'R7_IME_RED_REQUIRES_UNMODIFIED_764_PRODUCT'
}
$smoke='windows/desktop/tests/PicotooPet.Desktop.Core.SmokeTests/LocalEditorialStartupSmokeTests.cs'
$reviewed=@('.github/workflows/windows-ui-preview-release.yml','scripts/ci/Invoke-R7ImeRed.ps1',$smoke)
$changed=@(git diff --name-only $base HEAD)
if ($changed.Count -ne $reviewed.Count -or @($changed|Where-Object {$_ -cnotin $reviewed}).Count -ne 0) {
    throw 'R7_IME_RED_REQUIRES_EXACT_TEST_FILES_ONLY'
}
foreach ($path in @('windows/desktop/src','windows/desktop/native/local-editorial-media','windows/desktop/release','src','contracts')) {
    if ((git rev-parse "HEAD:$path").Trim() -cne (git rev-parse "${base}:$path").Trim()) { throw 'R7_IME_RED_PRODUCT_DRIFT' }
}
git diff --quiet HEAD
if($LASTEXITCODE -ne 0){throw 'R7_IME_RED_DIRTY_CHECKOUT'}
$project='tests/PicotooPet.Desktop.Core.SmokeTests/PicotooPet.Desktop.Core.SmokeTests.csproj'
Push-Location windows/desktop
try {
    if ((dotnet --version).Trim() -cne '10.0.302') { throw 'R7_IME_RED_PINNED_DOTNET_REQUIRED' }
    dotnet build $project -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'R7_IME_RED_BUILD_FAILURE_NOT_EXPECTED_TEST' }
    $result=@(dotnet run --project $project --configuration Release --no-build -- --local-editorial-startup-classification-only 2>&1 | ForEach-Object {$_.ToString()})
    $code=$LASTEXITCODE
    $result|Write-Host
    if ($code -ne 1 -or @($result | Where-Object {$_ -ceq 'PHASE2_CORE_SMOKE=FAIL | System.InvalidOperationException: LOCAL_EDITORIAL_IME_ISOLATION_RED: offline entry guard absent'}).Count -ne 1) {
        throw 'R7_IME_RED_INCONCLUSIVE'
    }
} finally { Pop-Location }
throw 'R7_IME_INTENTIONAL_TESTS_ONLY_RED: EXACT_OFFLINE_GUARD_ABSENT; NO_APP_LAUNCH; NO_PACKAGE; NO_INSTALL'
