# Pure bounded observation helpers shared verbatim with the separately reviewed
# outer candidate watchdog. They do not launch, open by PID, kill or authorize anything.
function Get-PreparedDirectorParentObservation{
 [CmdletBinding()]
 param([Parameter(Mandatory)][bool]$HandleSignaledBefore,[Parameter(Mandatory)][bool]$HandleSignaledAfter,
  [Parameter(Mandatory)][int]$RowCount,[Parameter(Mandatory)][bool]$RowIdentityComplete,
  [Parameter(Mandatory)][bool]$RowMatchesExactIdentity)
 if($HandleSignaledBefore -and !$HandleSignaledAfter){return 'Held'}
 if($RowCount -lt 0 -or $RowCount -gt 1){return 'Held'}
 if($RowCount -eq 0){
  if($RowIdentityComplete -or $RowMatchesExactIdentity){return 'Held'}
  if($HandleSignaledAfter){return 'Exited'}
  return 'Held'
 }
 if(!$RowIdentityComplete -or !$RowMatchesExactIdentity){return 'Held'}
 if($HandleSignaledAfter){return 'Exited'}
 return 'Active'
}
function Get-PreparedDirectorRetainedExitEvidence{
 [CmdletBinding()]
 param([Parameter(Mandatory)][Diagnostics.Process]$Process)
 # The caller retains this exact own Process SafeHandle from Start and verifies
 # its identity. Never resolve the process anew from a numeric PID.
 $handle=$Process.SafeHandle
 if($null -eq $handle -or $handle.IsInvalid -or $handle.IsClosed){throw [IO.InvalidDataException]::new('R9_RETAINED_PARENT_HANDLE_UNVERIFIED')}
 if(!$Process.WaitForExit(0)){return [ordered]@{signaled=$false;exit_code=$null}}
 # A signaled original handle is terminal even if a later PID lookup changes.
 # An actual foreign/reused PID row is still classified Held separately.
 return [ordered]@{signaled=$true;exit_code=[int]$Process.ExitCode}
}
