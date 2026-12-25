# Compile the pinned first-party library only on the official disposable Windows candidate.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$false
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
& (Join-Path $repo 'scripts\ci\Assert-R7HostedCheckout.ps1')
$source=Join-Path $repo 'windows\desktop\native\local-editorial-media'
$files=@(Get-ChildItem -LiteralPath $source -Force)
$inputs=@('local_editorial_media.cpp','local_editorial_media.h','local_editorial_media_policy.h')
if ($files.Count -ne $inputs.Count -or @($files | Where-Object {
    $_.PSIsContainer -or $_.Name -cnotin $inputs -or ($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
}).Count) { throw 'R7_UNREVIEWED_NATIVE_INPUT' }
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
$work=Join-Path $env:RUNNER_TEMP "r7-official-media-$env:GITHUB_RUN_ID-$env:GITHUB_RUN_ATTEMPT"
if (Test-Path -LiteralPath $work) { throw 'R7_BUILD_DIR_MUST_BE_FRESH' }
New-Item -ItemType Directory -Path $work | Out-Null
$leaf='PicotooPet.LocalEditorialMedia.v1'
$dll=Join-Path $work ($leaf+'.dll')
$importLib=Join-Path $work ($leaf+'.lib')
$cl=Join-Path $toolroot 'cl.exe'
$dump=Join-Path $toolroot 'dumpbin.exe'
$flags=@('/nologo','/std:c++17','/EHsc','/MT','/W4','/WX','/O2','/GS','/guard:cf','/utf-8','/DUNICODE','/D_UNICODE')
Push-Location $work
try {
    & $cl @flags /LD "/I$source" (Join-Path $source 'local_editorial_media.cpp') "/Fe$dll" /link "/IMPLIB:$importLib" /MACHINE:X64 /BREPRO /INCREMENTAL:NO /DYNAMICBASE /HIGHENTROPYVA /NXCOMPAT /GUARD:CF mfplat.lib mfreadwrite.lib mf.lib mfuuid.lib ole32.lib uuid.lib wintrust.lib crypt32.lib | Out-Host
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $dll -PathType Leaf)) { throw 'R7_FIRST_PARTY_NATIVE_BUILD_FAILED' }
    $headers=@(& $dump /nologo /headers $dll)
    if ($LASTEXITCODE -ne 0 -or !($headers -match '^\s*8664 machine \(x64\)') -or
        !($headers -match '^\s*DLL\s*$') -or !($headers -match '^\s*20B magic # \(PE32\+\)')) { throw 'R7_NOT_X64_NATIVE_DLL' }
    $exports=@(& $dump /nologo /exports $dll)
    if ($LASTEXITCODE -ne 0) { throw 'R7_EXPORT_INSPECTION_FAILED' }
    $symbols=@(foreach ($line in $exports) { if ($line -match '^\s*\d+\s+[0-9A-F]+\s+[0-9A-F]+\s+(\S+)\s*$') { $Matches[1] } })
    $expectedExports=@('R7Close','R7GetFailureSnapshot','R7Open','R7SetMuted','R7SetPaused','R7Tick')
    if ($symbols.Count -ne $expectedExports.Count -or (Compare-Object -CaseSensitive $expectedExports $symbols)) { throw 'R7_WRONG_DLL_ABI' }
    $deps=@(& $dump /nologo /dependents $dll)
    if ($LASTEXITCODE -ne 0) { throw 'R7_IMPORT_INSPECTION_FAILED' }
    $names=@(foreach ($line in $deps) { if($line -match '^\s+([A-Za-z0-9_.-]+\.dll)\s*$'){ $Matches[1].ToLowerInvariant() } })
    $systemOnly=@('kernel32.dll','ole32.dll','mfplat.dll','mfreadwrite.dll','mf.dll','wintrust.dll','crypt32.dll','advapi32.dll','user32.dll','oleaut32.dll','ntdll.dll')
    if (!$names.Count -or @($names | Where-Object { $_ -cnotin $systemOnly }).Count) { throw "R7_UNEXPECTED_NATIVE_IMPORT: $($names -join ',')" }
    $size=(Get-Item -LiteralPath $dll).Length
    if ($size -lt 4096 -or $size -gt 8MB) { throw 'R7_NATIVE_SIZE_OUT_OF_BOUNDS' }
    $sha=(Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($env:GITHUB_REF -cin @('refs/heads/validation/r8-offline-editorial-project-worklist-20261224','refs/heads/validation/r9-prepared-director-integrated-candidate-20261225')) {
        if ($sha -cne '16f9a34838f65e02d96f217360583cd59be9f7ece4ad866a2560a568097b0935' -or $size -ne 183808) { throw 'R8_FROZEN_770_NATIVE_BINARY_DRIFT' }
        Write-Host 'R8_EXACT_770_NATIVE_BINARY=PASS'
    }
    $testDir=New-Item -ItemType Directory -Path (Join-Path $work 'test-only')
    $testSrc=Join-Path $repo 'windows\desktop\tests\fixtures\local-editorial-playback\r7_local_editorial_media_contract_test.cpp'
    $testExe=Join-Path $testDir.FullName 'r7-contract-tests.exe'
    Copy-Item -LiteralPath $dll -Destination $testDir.FullName
    & $cl @flags "/I$source" $testSrc $importLib "/Fe$testExe" /link /MACHINE:X64 /INCREMENTAL:NO | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'R7_NATIVE_CONTRACT_BUILD_FAILED' }
    $out=@(& $testExe)
    if ($LASTEXITCODE -ne 0 -or @($out | Where-Object { $_ -ceq 'R7_NATIVE_CONTRACT_TESTS=PASS; NO_MEDIA_DEVICE; NO_PRODUCT_INSTALL' }).Count -ne 1) { throw 'R7_NATIVE_CONTRACT_NOT_PROVEN' }
    if (@($out | Where-Object { $_ -ceq 'R7_NATIVE_FAILURE_SNAPSHOT_TESTS=PASS; FIRST_FAILURE_PRESERVED; NO_MEDIA_DEVICE' }).Count -ne 1) { throw 'R7_NATIVE_FAILURE_SNAPSHOT_NOT_PROVEN' }
    if (@($out | Where-Object { $_ -ceq 'R7_AAC_DRAIN_SUFFIX_TESTS=PASS; BOUNDED_ONE_FRAME_DISCARD; NO_MEDIA_DEVICE' }).Count -ne 1) { throw 'R7_BOUNDED_AAC_DRAIN_SUFFIX_NOT_PROVEN' }
    $out | Write-Host
    $receipt=Join-Path $work 'receipt.json'
    $binding=[ordered]@{source_head=$env:GITHUB_SHA; run=$env:GITHUB_RUN_ID; attempt=$env:GITHUB_RUN_ATTEMPT; path="media-native/$leaf.dll"; sha256=$sha; size_bytes=$size;
        abi=1; sdk='10.0.26100.0'; toolset='14.52.37025'; exports=$symbols; imports=$names }
    [IO.File]::WriteAllText($receipt,($binding | ConvertTo-Json -Depth 4),[Text.UTF8Encoding]::new($false))
    Write-Host "R7_FIXED_NATIVE_PRODUCT_BUILD=PASS; SHA256=$sha; BYTES=$size; ABI=1"
    # Caller reads this fixed receipt and rechecks the copied DLL in its unchanged managed build environment.
} finally { Pop-Location }
