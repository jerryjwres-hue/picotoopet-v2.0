$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$helper = Join-Path $PSScriptRoot 'TerminalApphostCrashEvidence.ps1'
if (-not (Test-Path -LiteralPath $helper -PathType Leaf)) { throw 'TERMINAL_APPHOST_CRASH_EVENT_POLICY_RED: exact own-event evaluator absent' }
. $helper

function Assert-Exact([bool]$condition, [string]$case) {
    if (-not $condition) { throw ('TERMINAL_APPHOST_CRASH_EVENT_POLICY_TEST: ' + $case) }
}
$creation = [DateTime]::Parse('2026-01-01T00:00:00.1234567Z', [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
$end = $creation.AddSeconds(12)
$identity = [pscustomobject]@{ Pid = [uint32]321; CreationFileTime = [uint64]$creation.ToFileTimeUtc(); ImagePath = 'C:\Synthetic\PicotooPet.Desktop.Core.SmokeTests.exe' }
$pidHex = ('0x{0:x}' -f $identity.Pid)
$timeHex = ('0x{0:x}' -f $identity.CreationFileTime)
$xml = @"
<Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event"><System><Provider Name="Application Error"/><EventID>1000</EventID><Version>0</Version><TimeCreated SystemTime="2026-01-01T00:00:05.0000000Z"/><Execution ProcessID="999"/><Channel>Application</Channel></System><EventData><Data Name="AppName">PicotooPet.Desktop.Core.SmokeTests.exe</Data><Data Name="ProcessId">$pidHex</Data><Data Name="ProcessCreationTime">$timeHex</Data><Data Name="AppPath">C:\Synthetic\PicotooPet.Desktop.Core.SmokeTests.exe</Data><Data Name="ExceptionCode">c0000005</Data><Data Name="ModuleName">coreclr.dll</Data><Data Name="FaultingOffset">0000000000012d4e</Data></EventData></Event>
"@
$expected = 'WINDOWS_CORE_TERMINAL_APPHOST_CRASH_EVENT=MATCHED; EVENT_ID=1000; EXCEPTION_HEX=C0000005; MODULE=CORECLR; FAULT_OFFSET_HEX=0000000000012D4E'
$unknown = 'WINDOWS_CORE_TERMINAL_APPHOST_CRASH_EVENT=UNKNOWN; REASON=EVENT_SCHEMA_OR_IDENTITY'
Assert-Exact ((ConvertFrom-TerminalApphostCrashXml $xml $identity 'C0000005' $end) -ceq $expected) 'VALID_OWN_EVENT'
Assert-Exact ((ConvertFrom-TerminalApphostCrashXml ($xml.Replace('coreclr.dll','unknown-test.dll')) $identity 'C0000005' $end) -cmatch '^WINDOWS_CORE_TERMINAL_APPHOST_CRASH_EVENT=MATCHED; EVENT_ID=1000; EXCEPTION_HEX=C0000005; MODULE=OTHER_SHA256:[0-9a-f]{64}; FAULT_OFFSET_HEX=0000000000012D4E$') 'HASH_ONLY_OTHER_MODULE'
Assert-Exact ((ConvertFrom-TerminalApphostCrashXml ($xml.Replace('ProcessID="999"','ProcessID="123"')) $identity 'C0000005' $end) -ceq $expected) 'IGNORE_PROVIDER_PID'
$bad = [ordered]@{
    WRONG_PID = $xml.Replace(">$pidHex<",'>0x142<')
    WRONG_CREATION = $xml.Replace(">$timeHex<",'>0x1<')
    WRONG_IMAGE = $xml.Replace('C:\Synthetic\PicotooPet.Desktop.Core.SmokeTests.exe','C:\Other\PicotooPet.Desktop.Core.SmokeTests.exe')
    WRONG_NAME = $xml.Replace('>PicotooPet.Desktop.Core.SmokeTests.exe<','>other.exe<')
    WRONG_PROVIDER = $xml.Replace('Application Error','Other Provider')
    WRONG_ID = $xml.Replace('<EventID>1000','<EventID>1001')
    WRONG_VERSION = $xml.Replace('<Version>0','<Version>1')
    WRONG_CHANNEL = $xml.Replace('<Channel>Application','<Channel>System')
    BEFORE_PROCESS = $xml.Replace('2026-01-01T00:00:05.0000000Z','2025-12-31T23:59:59.0000000Z')
    AFTER_QUERY = $xml.Replace('2026-01-01T00:00:05.0000000Z','2026-01-01T00:00:13.0000000Z')
    UNPARSEABLE_TIME = $xml.Replace('2026-01-01T00:00:05.0000000Z','unknown')
    WRONG_EXCEPTION = $xml.Replace('c0000005','c00000fd')
    RAW_MODULE_PATH = $xml.Replace('coreclr.dll','C:\Other\secret.dll')
    BAD_MODULE = $xml.Replace('coreclr.dll','<broken')
    UNKNOWN_OFFSET = $xml.Replace('0000000000012d4e','nothex')
    MISSING_CREATION = $xml.Replace('<Data Name="ProcessCreationTime">','<Data Name="UnknownCreationTime">')
    DUPLICATE_PID = $xml.Replace('</EventData>',"<Data Name=""ProcessId"">$pidHex</Data></EventData>")
    DUPLICATE_OFFSET = $xml.Replace('</EventData>','<Data Name="FaultingOffset">1</Data></EventData>')
    DTD = '<!DOCTYPE Event [<!ENTITY external SYSTEM "file:///unreadable">]>' + $xml
}
foreach ($entry in $bad.GetEnumerator()) {
    Assert-Exact ((ConvertFrom-TerminalApphostCrashXml $entry.Value $identity 'C0000005' $end) -ceq $unknown) $entry.Key
}
Assert-Exact ((ConvertFrom-TerminalApphostCrashXml ('x' * 16385) $identity 'C0000005' $end) -ceq $unknown) 'XML_CAP'
$query = New-TerminalApphostCrashXPath $identity
Assert-Exact ($query.Contains("Data[@Name='ProcessId']='$pidHex'",[StringComparison]::Ordinal) -and
    $query.Contains("Data[@Name='ProcessCreationTime']='$timeHex'",[StringComparison]::Ordinal) -and
    $query.Contains("Data[@Name='AppName']='PicotooPet.Desktop.Core.SmokeTests.exe'",[StringComparison]::Ordinal) -and
    $query.Contains("Provider[@Name='Application Error']",[StringComparison]::Ordinal) -and
    $query.Contains('EventID=1000',[StringComparison]::Ordinal) -and
    $query.Contains('timediff(@SystemTime) <= 360000',[StringComparison]::Ordinal) -and
    -not $query.Contains('Execution',[StringComparison]::Ordinal)) 'OWN_FILTER_ONLY'
# Compile P/Invoke definitions only; no native/process/event adapter invoked.
Initialize-TerminalApphostCrashNative
Assert-Exact ($null -ne ('PicotooPet.TerminalProof.ApphostCrashNative' -as [type])) 'NATIVE_ABI_DECLARATIONS_COMPILE'
Write-Output 'TERMINAL_APPHOST_CRASH_EVENT_POLICY=PASS; EXACT_OWN_IDENTITY; NO_NATIVE_EVENT_QUERY; NO_RAW'
