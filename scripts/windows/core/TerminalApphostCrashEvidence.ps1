# Hosted terminal fixture diagnostic only. Never an admission or success gate.
# No event text, process identity, image path, dump, token or raw exception
# is returned. The pure parser below never performs I/O or native calls.
function Initialize-TerminalApphostCrashNative {
    if ($null -ne ('PicotooPet.TerminalProof.ApphostCrashNative' -as [type])) { return }
    Add-Type -ErrorAction Stop -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
namespace PicotooPet.TerminalProof
{
    public static class ApphostCrashNative
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct FileTime
        {
            internal uint Low, High;
            internal ulong Value => ((ulong)High << 32) | Low;
        }
        public sealed class Identity
        {
            public uint Pid { get; }
            public ulong CreationFileTime { get; }
            public string ImagePath { get; }
            internal Identity(uint pid, ulong created, string path)
            { Pid = pid; CreationFileTime = created; ImagePath = path; }
        }
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", ExactSpelling=true, SetLastError=true)]
        private static extern uint GetProcessId(SafeProcessHandle process);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", ExactSpelling=true, SetLastError=true)]
        [return:MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessTimes(SafeProcessHandle process, out FileTime creation,
            out FileTime exit, out FileTime kernel, out FileTime user);
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true, SetLastError=true)]
        [return:MarshalAs(UnmanagedType.Bool)]
        private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags,
            [Out] StringBuilder image, ref uint size);

        // The caller supplies Process.Start's retained SafeProcessHandle, never
        // a PID-opened replacement. The expected WinExe path is PE-checked
        // by the existing workflow. These observations do not acquire rights.
        public static Identity Capture(SafeProcessHandle process, uint pid, string expectedImage)
        {
            if(process.IsInvalid || process.IsClosed || pid == 0 || GetProcessId(process) != pid ||
                !GetProcessTimes(process,out var created,out _,out _,out _) || created.Value == 0)
                return null;
            var image = new StringBuilder(32768);
            uint size = (uint)image.Capacity;
            if(!QueryFullProcessImageNameW(process,0,image,ref size) || size == 0 ||
                size >= image.Capacity || size != image.Length ||
                !string.Equals(image.ToString(),expectedImage,StringComparison.OrdinalIgnoreCase))
                return null;
            return new Identity(pid,created.Value,image.ToString());
        }
        public static bool MatchesExited(SafeProcessHandle process, Identity expected)
        {
            return !process.IsClosed && !process.IsInvalid && GetProcessId(process) == expected.Pid &&
                GetProcessTimes(process,out var created,out var exit,out _,out _) &&
                created.Value == expected.CreationFileTime && exit.Value > created.Value &&
                exit.Value - created.Value <= 3600000000UL;
        }
    }
}
"@
}

function Test-TerminalApphostCrashHostedScope {
    return ($IsWindows -and $env:GITHUB_ACTIONS -ceq 'true' -and
        $env:RUNNER_ENVIRONMENT -ceq 'github-hosted' -and $env:RUNNER_OS -ceq 'Windows' -and
        $env:GITHUB_EVENT_NAME -ceq 'workflow_dispatch' -and $env:GITHUB_RUN_ATTEMPT -ceq '1' -and
        $env:GITHUB_REPOSITORY -ceq 'jerryjwres-hue/picotoopet-v2.0' -and
        $env:GITHUB_REF -ceq 'refs/heads/validation/windows-core-terminal-proof-eval-20261226-r9')
}

function Get-TerminalApphostCrashIdentity([Diagnostics.Process]$Process, [string]$ExpectedImage) {
    try {
        if (-not (Test-TerminalApphostCrashHostedScope)) { return $null }
        return [PicotooPet.TerminalProof.ApphostCrashNative]::Capture($Process.SafeHandle,[uint32]$Process.Id,$ExpectedImage)
    } catch { return $null }
}

function New-TerminalApphostCrashXPath($Identity) {
    if ($null -eq $Identity -or [uint32]$Identity.Pid -eq 0 -or [uint64]$Identity.CreationFileTime -eq 0 -or
        [IO.Path]::GetFileName($Identity.ImagePath) -cne 'PicotooPet.Desktop.Core.SmokeTests.exe') {
        throw 'TERMINAL_APPHOST_CRASH_IDENTITY_NOT_BOUND'
    }
    $ownPid = '0x' + ([uint32]$Identity.Pid).ToString('x',[Globalization.CultureInfo]::InvariantCulture)
    $ownTime = '0x' + ([uint64]$Identity.CreationFileTime).ToString('x',[Globalization.CultureInfo]::InvariantCulture)
    # Exact named EventData fields, NOT the event provider's Execution PID.
    # Only this invocation's own process enters the result set. No fallback
    # to scanning other Application events or to matching by name alone.
    return "*[System[Provider[@Name='Application Error'] and EventID=1000 and Version=0 and TimeCreated[timediff(@SystemTime) <= 360000]] and EventData[Data[@Name='ProcessId']='$ownPid' and Data[@Name='ProcessCreationTime']='$ownTime' and Data[@Name='AppName']='PicotooPet.Desktop.Core.SmokeTests.exe']]"
}

function ConvertFrom-TerminalApphostCrashXml([string]$Text, $Identity, [string]$ExitHex, [DateTime]$QueryEndUtc) {
    $unknown = 'WINDOWS_CORE_TERMINAL_APPHOST_CRASH_EVENT=UNKNOWN; REASON=EVENT_SCHEMA_OR_IDENTITY'
    try {
        if ($null -eq $Identity -or $Text.Length -eq 0 -or $Text.Length -gt 16384 -or
            $ExitHex -cnotmatch '^[0-9A-F]{8}$' -or $ExitHex -ceq '00000000' -or
            $QueryEndUtc.Kind -ne [DateTimeKind]::Utc) { return $unknown }
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null
        $settings.MaxCharactersInDocument = 16384
        $stringReader = [IO.StringReader]::new($Text)
        try {
            $reader = [Xml.XmlReader]::Create($stringReader,$settings)
            try {
                $doc = [Xml.XmlDocument]::new()
                $doc.XmlResolver = $null
                $doc.Load($reader)
            } finally { $reader.Dispose() }
        } finally { $stringReader.Dispose() }
        $ns = [Xml.XmlNamespaceManager]::new($doc.NameTable)
        $ns.AddNamespace('e','http://schemas.microsoft.com/win/2004/08/events/event')
        $system = @($doc.SelectNodes('/e:Event/e:System',$ns))
        $eventData = @($doc.SelectNodes('/e:Event/e:EventData',$ns))
        if ($system.Count -ne 1 -or $eventData.Count -ne 1) { return $unknown }
        $provider = @($system[0].SelectNodes('e:Provider',$ns))
        $eventId = @($system[0].SelectNodes('e:EventID',$ns))
        $version = @($system[0].SelectNodes('e:Version',$ns))
        $channel = @($system[0].SelectNodes('e:Channel',$ns))
        $time = @($system[0].SelectNodes('e:TimeCreated',$ns))
        if ($provider.Count -ne 1 -or $provider[0].GetAttribute('Name') -cne 'Application Error' -or
            $eventId.Count -ne 1 -or $eventId[0].InnerText -cne '1000' -or
            $version.Count -ne 1 -or $version[0].InnerText -cne '0' -or
            $channel.Count -ne 1 -or $channel[0].InnerText -cne 'Application' -or $time.Count -ne 1) { return $unknown }
        $createdUtc = [DateTime]::FromFileTimeUtc([long]$Identity.CreationFileTime)
        $stamp = $time[0].GetAttribute('SystemTime')
        if ($stamp -cnotmatch '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]{1,7})?Z$') { return $unknown }
        $occurred = [DateTime]::Parse($stamp,[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind)
        if ($occurred.Kind -ne [DateTimeKind]::Utc -or $occurred -lt $createdUtc -or $occurred -gt $QueryEndUtc -or
            $QueryEndUtc -lt $createdUtc -or $QueryEndUtc.Subtract($createdUtc).TotalSeconds -gt 360) { return $unknown }
        $fields = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
        $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $data = @($eventData[0].SelectNodes('e:Data',$ns))
        if ($data.Count -gt 32) { return $unknown }
        foreach ($node in $data) {
            $name = $node.GetAttribute('Name')
            if ($name -cnotmatch '^[A-Za-z][A-Za-z0-9]{0,63}$' -or -not $names.Add($name) -or
                $node.InnerText.Length -gt 4096 -or @($node.ChildNodes | Where-Object { $_.NodeType -ne [Xml.XmlNodeType]::Text }).Count -ne 0) { return $unknown }
            $fields.Add($name,$node.InnerText)
        }
        foreach ($required in @('AppName','ProcessId','ProcessCreationTime','AppPath','ExceptionCode','ModuleName','FaultingOffset')) {
            if (-not $fields.ContainsKey($required)) { return $unknown }
        }
        if ($fields['AppName'] -cne 'PicotooPet.Desktop.Core.SmokeTests.exe' -or
            -not [string]::Equals($fields['AppPath'],$Identity.ImagePath,[StringComparison]::OrdinalIgnoreCase) -or
            $fields['ProcessId'] -cnotmatch '^0x[0-9a-fA-F]{1,8}$' -or
            $fields['ProcessCreationTime'] -cnotmatch '^0x[0-9a-fA-F]{1,16}$' -or
            [Convert]::ToUInt32($fields['ProcessId'].Substring(2),16) -ne [uint32]$Identity.Pid -or
            [Convert]::ToUInt64($fields['ProcessCreationTime'].Substring(2),16) -ne [uint64]$Identity.CreationFileTime -or
            $fields['ExceptionCode'] -cnotmatch '^[0-9a-fA-F]{8}$' -or
            $fields['ExceptionCode'].ToUpperInvariant() -cne $ExitHex -or
            $fields['FaultingOffset'] -cnotmatch '^[0-9a-fA-F]{1,16}$' -or
            $fields['ModuleName'] -cnotmatch '^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$') { return $unknown }
        $module = switch ($fields['ModuleName'].ToLowerInvariant()) {
            'picotoopet.desktop.core.smoketests.exe' { 'APPHOST'; break }
            'coreclr.dll' { 'CORECLR'; break }
            'clrjit.dll' { 'CLRJIT'; break }
            'hostfxr.dll' { 'HOSTFXR'; break }
            'hostpolicy.dll' { 'HOSTPOLICY'; break }
            'ntdll.dll' { 'NTDLL'; break }
            'kernelbase.dll' { 'KERNELBASE'; break }
            'kernel32.dll' { 'KERNEL32'; break }
            'ucrtbase.dll' { 'UCRTBASE'; break }
            'ws2_32.dll' { 'WS2_32'; break }
            'mswsock.dll' { 'MSWSOCK'; break }
            'advapi32.dll' { 'ADVAPI32'; break }
            'sechost.dll' { 'SECHOST'; break }
            default {
                $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
                    [Text.Encoding]::ASCII.GetBytes($fields['ModuleName'].ToLowerInvariant()))).ToLowerInvariant()
                'OTHER_SHA256:' + $digest
            }
        }
        $offset = [Convert]::ToUInt64($fields['FaultingOffset'],16).ToString('X16',[Globalization.CultureInfo]::InvariantCulture)
        return "WINDOWS_CORE_TERMINAL_APPHOST_CRASH_EVENT=MATCHED; EVENT_ID=1000; EXCEPTION_HEX=$ExitHex; MODULE=$module; FAULT_OFFSET_HEX=$offset"
    } catch { return $unknown }
}

function Get-TerminalApphostCrashEvidence([Diagnostics.Process]$Process, $Identity, [string]$ExitHex) {
    $prefix = 'WINDOWS_CORE_TERMINAL_APPHOST_CRASH_EVENT=UNKNOWN; REASON='
    $result = $prefix + 'QUERY_UNAVAILABLE'
    $reader = $null
    $first = $null
    $second = $null
    try {
        if (-not (Test-TerminalApphostCrashHostedScope) -or $null -eq $Identity -or
            -not $Process.HasExited -or $Process.ExitCode.ToString('X8',[Globalization.CultureInfo]::InvariantCulture) -cne $ExitHex -or
            -not [PicotooPet.TerminalProof.ApphostCrashNative]::MatchesExited($Process.SafeHandle,$Identity)) {
            $result = $prefix + 'IDENTITY_UNVERIFIED'
        } else {
            $endUtc = [DateTime]::UtcNow
            $xpath = New-TerminalApphostCrashXPath $Identity
            $query = [Diagnostics.Eventing.Reader.EventLogQuery]::new('Application',[Diagnostics.Eventing.Reader.PathType]::LogName,$xpath)
            $reader = [Diagnostics.Eventing.Reader.EventLogReader]::new($query)
            $reader.BatchSize = 1
            # Single bounded query; no retry or waiting for event creation.
            # The second read detects ambiguity. A timeout is UNKNOWN.
            $first = $reader.ReadEvent([TimeSpan]::FromMilliseconds(750))
            if ($null -eq $first) { $result = $prefix + 'NO_EXACT_EVENT' }
            else {
                $second = $reader.ReadEvent([TimeSpan]::FromMilliseconds(750))
                if ($null -ne $second) { $result = $prefix + 'AMBIGUOUS' }
                elseif ($first.ProviderName -cne 'Application Error' -or $first.Id -ne 1000 -or
                    $first.Version -ne 0 -or $first.LogName -cne 'Application') { $result = $prefix + 'EVENT_SCHEMA_OR_IDENTITY' }
                else { $result = ConvertFrom-TerminalApphostCrashXml ($first.ToXml()) $Identity $ExitHex $endUtc }
            }
        }
    } catch { $result = $prefix + 'QUERY_UNAVAILABLE' }
    finally {
        # All locally held query/event objects close even on failure.
        foreach ($item in @($second,$first,$reader)) {
            if ($null -ne $item) {
                try { $item.Dispose() } catch { $result = $prefix + 'QUERY_UNAVAILABLE' }
            }
        }
    }
    return $result
}
