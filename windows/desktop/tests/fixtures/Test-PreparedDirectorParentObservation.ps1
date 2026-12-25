# Hosted validation only. Future helper is shared verbatim with the private outer
# watchdog; no user-path, renderer, registry, credential, or runtime operations.
[CmdletBinding()]
param([string]$GuiFixturePath='')
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
function Require([bool]$Condition,[string]$Reason){if(!$Condition){throw [InvalidOperationException]::new($Reason)}}
$desktop=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$helper=Join-Path $desktop 'scripts\PreparedDirectorParentObservation.ps1'
if(!(Test-Path -LiteralPath $helper -PathType Leaf)){throw [InvalidOperationException]::new('PREPARED_DIRECTOR_PARENT_EXIT_RED: retained observation helper absent')}
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($helper,[ref]$tokens,[ref]$errors)
Require ($errors.Count -eq 0 -and $null -eq $ast.ParamBlock -and $null -eq $ast.BeginBlock -and $null -eq $ast.ProcessBlock -and
 $null -eq $ast.DynamicParamBlock -and $null -eq $ast.CleanBlock) 'parent observation helper syntax and no top-level executable blocks'
$statements=@($ast.EndBlock.Statements)
Require ($statements.Count -eq 2 -and @($statements|Where-Object{$_ -isnot [Management.Automation.Language.FunctionDefinitionAst]}).Count -eq 0) 'pure helper functions only'
$names=@($statements|ForEach-Object{$_.Name}|Sort-Object -CaseSensitive)
Require (($names -join ',') -ceq 'Get-PreparedDirectorParentObservation,Get-PreparedDirectorRetainedExitEvidence') 'exact helper names'
. $helper

function Case([bool]$Before,[bool]$After,[int]$Rows,[bool]$Complete,[bool]$Match,[string]$Expected){
 $actual=Get-PreparedDirectorParentObservation -HandleSignaledBefore:$Before -HandleSignaledAfter:$After -RowCount $Rows -RowIdentityComplete:$Complete -RowMatchesExactIdentity:$Match
 Require ($actual -ceq $Expected) 'retained parent observation classification'
}
Case $false $false 1 $true $true 'Active'
Case $false $false 0 $false $false 'Held'
Case $false $false 1 $false $false 'Held'
Case $false $false 1 $true $false 'Held'
Case $false $true 0 $false $false 'Exited'
Case $false $true 1 $true $true 'Exited'
Case $true $true 0 $false $false 'Exited'
Case $false $true 1 $false $false 'Held'
Case $false $true 1 $true $false 'Held'
Case $true $true 1 $true $false 'Held'
Case $false $true 2 $true $true 'Held'
Case $true $false 0 $false $false 'Held'

# Actual harmless GUI apphost fixture, ONLY genuine GitHub-hosted Windows.
# No console infrastructure child, fixed known exit, no production program.
Require ($IsWindows -and $env:CI -ceq 'true' -and $env:GITHUB_ACTIONS -ceq 'true' -and $env:RUNNER_ENVIRONMENT -ceq 'github-hosted') 'hosted GUI only'
Require (![string]::IsNullOrWhiteSpace($GuiFixturePath)) 'actual GUI fixture path required'
$fixture=Get-Item -LiteralPath $GuiFixturePath -Force
Require (!$fixture.PSIsContainer -and $fixture.Name -ceq 'PicotooPet.Desktop.Core.SmokeTests.exe' -and
 ($fixture.FullName.StartsWith([IO.Path]::GetFullPath($env:GITHUB_WORKSPACE)+'\',[StringComparison]::OrdinalIgnoreCase) -or
  $fixture.FullName.StartsWith([IO.Path]::GetFullPath($env:RUNNER_TEMP)+'\',[StringComparison]::OrdinalIgnoreCase))) 'exact hosted fixture'
$directory=$fixture
while($null -ne $directory){
 Require (($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0) 'ordinary hosted fixture'
 $directory=if($directory -is [IO.FileInfo]){$directory.Directory}else{$directory.Parent}
}
$stream=[IO.FileStream]::new($fixture.FullName,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
try{
 $binary=[IO.BinaryReader]::new($stream,[Text.Encoding]::UTF8,$true)
 try{
  Require ($binary.ReadUInt16() -eq 0x5a4d) 'GUI fixture DOS header'
  $stream.Position=0x3c;$pe=$binary.ReadInt32()
  Require ($pe -gt 0 -and $pe+94 -lt $stream.Length) 'GUI fixture PE bound'
  $stream.Position=$pe;Require ($binary.ReadUInt32() -eq 0x4550) 'GUI fixture PE signature'
  $stream.Position=$pe+24+68;Require ($binary.ReadUInt16() -eq 2) 'Windows GUI subsystem required'
 }finally{$binary.Dispose()}
 $si=[Diagnostics.ProcessStartInfo]::new()
 $si.FileName=$fixture.FullName;$si.UseShellExecute=$false;$si.CreateNoWindow=$true
 $si.RedirectStandardInput=$true;$si.RedirectStandardOutput=$true;$si.RedirectStandardError=$true
 $si.ArgumentList.Add('--prepared-director-retained-parent-exit-fixture')
 $proc=[Diagnostics.Process]::new();$proc.StartInfo=$si;$started=$false
 try{
  Require ($proc.Start()) 'own GUI fixture start';$started=$true;$null=$proc.SafeHandle
  $buf=[char[]]::new(64);$offset=0;$clock=[Diagnostics.Stopwatch]::StartNew()
  while($offset -lt $buf.Length){
   $task=$proc.StandardOutput.ReadAsync($buf,$offset,1)
   Require ($task.Wait([Math]::Max(1,5000-[int]$clock.ElapsedMilliseconds)) -and $clock.ElapsedMilliseconds -le 5000) 'bounded fixture awaiting marker'
   $n=$task.GetAwaiter().GetResult();Require ($n -eq 1) 'actual fixture marker incomplete'
   $offset+=$n;if($buf[$offset-1] -eq [char]10){break}
  }
  Require (([string]::new($buf,0,$offset).TrimEnd([char[]]@(13,10))) -ceq 'PARENT_EXIT_FIXTURE_WAITING') 'actual owned waiting marker'
  $before=Get-PreparedDirectorRetainedExitEvidence -Process $proc
  Require ($before.signaled -eq $false -and $null -eq $before.exit_code) 'live handle has no fabricated exit code'
  $proc.StandardInput.WriteLine('exit');$proc.StandardInput.Flush();$proc.StandardInput.Close()
  Require ($proc.WaitForExit(5000)) 'own benign GUI fixture exit'
  $after=Get-PreparedDirectorRetainedExitEvidence -Process $proc
  Require ($after.signaled -eq $true -and $after.exit_code -eq 17) 'actual retained exit code from own handle'
  $buf=[char[]]::new(16);$out=$proc.StandardOutput.ReadAsync($buf,0,$buf.Length)
  Require ($out.Wait(1000) -and $out.GetAwaiter().GetResult() -eq 0) 'actual stdout EOF'
  $err=$proc.StandardError.ReadAsync($buf,0,$buf.Length)
  Require ($err.Wait(1000) -and $err.GetAwaiter().GetResult() -eq 0) 'actual stderr EOF'
 }finally{
  if($started -and !$proc.HasExited){$proc.Kill($false);[void]$proc.WaitForExit(5000)}
  $proc.Dispose()
 }
}finally{$stream.Dispose()}
'PREPARED_DIRECTOR_PARENT_EXIT=PASS; SYNTHETIC_RACE_AND_ACTUAL_HOSTED_GUI_EXIT; NO_RENDERER'
