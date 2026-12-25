# Guard exact reviewed R7, R8 and R9 preview refs separately. No local or PR fallback.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$branch='validation/r7-offline-editorial-player-20261224'
$pinFile='r7-reviewed-trees.json'
if ($env:GITHUB_REF -ceq 'refs/heads/validation/r8-offline-editorial-project-worklist-20261224') {
    $branch='validation/r8-offline-editorial-project-worklist-20261224'
    $pinFile='r8-reviewed-trees.json'
}
elseif ($env:GITHUB_REF -ceq 'refs/heads/validation/r9-prepared-director-integrated-candidate-20261225') {
    $branch='validation/r9-prepared-director-integrated-candidate-20261225'
    $pinFile='r9-reviewed-trees.json'
}
$ref="refs/heads/$branch"
$repo='jerryjwres-hue/picotoopet-v2.0'
$head=(git -C $env:GITHUB_WORKSPACE rev-parse HEAD).Trim()
if ($env:GITHUB_ACTIONS -cne 'true' -or $env:RUNNER_ENVIRONMENT -cne 'github-hosted' -or
    $env:RUNNER_OS -cne 'Windows' -or $env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
    $env:GITHUB_REPOSITORY -cne $repo -or $env:GITHUB_REF -cne $ref -or $env:GITHUB_REF_NAME -cne $branch -or
    $env:GITHUB_WORKFLOW_REF -cne "$repo/.github/workflows/windows-ui-preview-release.yml@$ref" -or
    $env:GITHUB_HEAD_REF -or $env:PICOTOO_SOURCE_REF -cne $branch -or $head -cnotmatch '^[a-f0-9]{40}$' -or
    $env:GITHUB_SHA -cne $head -or $env:GITHUB_WORKFLOW_SHA -cne $head -or $env:PICOTOO_SOURCE_HEAD_SHA -cne $head) {
    throw 'R7_EXACT_HOSTED_CHECKOUT_REQUIRED'
}
$event=Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json
if ($event.ref -cnotin @($branch,$ref) -or $event.repository.full_name -cne $repo -or
    $event.PSObject.Properties.Name -contains 'pull_request') { throw 'R7_WRONG_REAL_EVENT' }
$pins=Get-Content -LiteralPath (Join-Path $PSScriptRoot $pinFile) -Raw | ConvertFrom-Json -AsHashtable
$required=@('windows/desktop','windows/desktop/src','windows/desktop/native/local-editorial-media','windows/desktop/release','src','contracts')
$r9=$pinFile -ceq 'r9-reviewed-trees.json'
if ($r9) { $required += 'tests' }
if ($pins.Count -ne $required.Count) { throw 'R7_UNREVIEWED_PIN_FILE' }
foreach ($path in $required) {
    if (!$pins.Contains($path) -or $pins[$path] -cnotmatch '^[a-f0-9]{40}$' -or
        (git -C $env:GITHUB_WORKSPACE rev-parse "HEAD:$path").Trim() -cne $pins[$path]) {
        throw "R7_REVIEWED_SOURCE_TREE_MISMATCH: $path"
    }
}
if ($pins['windows/desktop/release'] -cne '5f4f2ae79a283b3ee2b65a55f069e52133d3d3b9' -or
    (!$r9 -and $pins['src'] -cne '7f43e929dad43db2842694ae9547d8bd3e96b95c') -or
    $pins['contracts'] -cne 'b13814015a3367d4c5aa30b7917aeeac275a9dfe') { throw 'R7_FROZEN_LIFECYCLE_CORE_OR_CONTRACT_CHANGED' }
if ($r9 -and ($pins['src'] -cne '986196c591233b7b567c75cc346caade61e53cb9' -or
    $pins['tests'] -cne '9a2dd1d88eaef8654b5af0f5fd7d7be933331d12' -or
    (git -C $env:GITHUB_WORKSPACE rev-parse 'HEAD:src/picotoopet_core').Trim() -cne '707e8e8dfd7e38a4936f76f0343dcb2134555057')) {
    throw 'R9_REVIEWED_CORE_OR_TEST_TREE_CHANGED'
}
if ($pinFile -cin @('r8-reviewed-trees.json','r9-reviewed-trees.json') -and $pins['windows/desktop/native/local-editorial-media'] -cne '993ce7ef27de996a1a8fac28d9069c4de5d79899') {
    throw 'R8_FROZEN_770_NATIVE_TREE_CHANGED'
}
git -C $env:GITHUB_WORKSPACE diff --quiet HEAD -- windows/desktop src contracts scripts/ci
if ($LASTEXITCODE -ne 0) { throw 'R7_DIRTY_PRODUCT_OR_BUILDER' }
if ($r9) {
    git -C $env:GITHUB_WORKSPACE diff --quiet HEAD -- tests .github/workflows/windows-ui-preview-release.yml .github/workflows/macos-core-slice-b-ci.yml
    if ($LASTEXITCODE -ne 0) { throw 'R9_DIRTY_TEST_OR_OFFICIAL_WORKFLOW' }
    Write-Host 'R9_REVIEWED_CORE_AND_TESTS=PASS; NATIVE_RELEASE_CONTRACTS_FROZEN=TRUE'
}
Write-Host "R7_REVIEWED_TREES=PASS; SOURCE=$head; NATIVE=$($pins['windows/desktop/native/local-editorial-media'])"
