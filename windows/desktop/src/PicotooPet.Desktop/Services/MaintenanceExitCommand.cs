using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PicotooPet.Desktop.Services;

// This channel accepts ONE fixed maintenance verb. No credentials, paths, IDs, code, network
// endpoint, shell command, worker job, or install/rollback commands cross it.
internal static class MaintenanceExitCommand
{
    internal const string Mode = "--maintenance-exit";
    private const byte Request = 1;
    private const byte DeliveryReceipt = 0xA5;
    internal enum ExitReply : byte { Accepted = 0, Busy = 2, Disabled = 3, Unavailable = 4, Invalid = 5 }
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(3);

    internal static async Task<int> RunAsync(string[] args)
    {
        ExitReply result = ExitReply.Invalid;
        if (args.Length == 1 && string.Equals(args[0], Mode, StringComparison.Ordinal))
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                using var process = Process.GetCurrentProcess();
                using var budget = new CancellationTokenSource(Deadline);
                using var pipe = new NamedPipeClientStream(".", Name(identity, process.SessionId),
                    PipeDirection.InOut, PipeOptions.Asynchronous,
                    TokenImpersonationLevel.Identification);
                await pipe.ConnectAsync(budget.Token).ConfigureAwait(false);
                // The pipe is owned by the exact user SID, not the token's default owner
                // (which can be the Administrators group for an elevated process).
                var expectedOwner = identity.User ?? throw new UnauthorizedAccessException();
                var actualOwner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
                if (!expectedOwner.Equals(actualOwner)
                    || !GetNamedPipeServerSessionId(pipe.SafePipeHandle, out var session)
                    || session != (uint)process.SessionId)
                    throw new IOException();
                pipe.ReadMode = PipeTransmissionMode.Message;
                await pipe.WriteAsync(new byte[] { Request }, budget.Token).ConfigureAwait(false);
                var answer = new byte[1];
                await pipe.ReadExactlyAsync(answer, budget.Token).ConfigureAwait(false);
                await pipe.WriteAsync(new byte[] { DeliveryReceipt }, budget.Token).ConfigureAwait(false);
                result = pipe.IsMessageComplete && Enum.IsDefined((ExitReply)answer[0])
                    ? (ExitReply)answer[0] : ExitReply.Unavailable;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException
                or UnauthorizedAccessException or InvalidOperationException or System.Security.SecurityException)
            { result = ExitReply.Unavailable; }
        }
        Console.Out.WriteLine("PICOTOOPET_MAINTENANCE_EXIT=" + result.ToString().ToUpperInvariant());
        return (int)result;
    }

    private static string Name(WindowsIdentity identity, int session)
        => "PicotooPetV2.MaintenanceExit.v1." + (identity.User?.Value ?? throw new UnauthorizedAccessException())
            + "." + session.ToString(CultureInfo.InvariantCulture);

    internal static async Task ListenAsync(
        Func<Action<ExitReply>, Task, CancellationToken, Task> onRequest, CancellationToken stop)
    {
        using var user = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        var owner = user.User ?? throw new UnauthorizedAccessException();
        var acl = new PipeSecurity();
        acl.SetOwner(owner);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
        // A preexisting endpoint is never joined; a collision disables only unattended exit.
        using var pipe = NamedPipeServerStreamAcl.Create(Name(user, process.SessionId),
            PipeDirection.InOut, 1, PipeTransmissionMode.Message, PipeOptions.FirstPipeInstance | PipeOptions.Asynchronous,
            64, 64, acl);
        while (!stop.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
            try
            {
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stop);
                budget.CancelAfter(Deadline);
                if (!GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var session)
                    || session != (uint)process.SessionId)
                    continue;
                var verb = new byte[1];
                await pipe.ReadExactlyAsync(verb, budget.Token).ConfigureAwait(false);
                var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    if (verb[0] != Request || !pipe.IsMessageComplete)
                        pipe.WriteByte((byte)ExitReply.Invalid);
                    else
                        await onRequest(r => pipe.WriteByte((byte)r), delivered.Task, budget.Token)
                            .ConfigureAwait(false);

                    // DisconnectNamedPipe can discard unread responses. Keep the handle alive
                    // until the local client reads our one-byte reply, disconnects, or times out.
                    // Independent from the listener's shutdown token; never block UI or worker.
                    using var receiptBudget = new CancellationTokenSource(Deadline);
                    var receipt = new byte[1];
                    await pipe.ReadExactlyAsync(receipt, receiptBudget.Token).ConfigureAwait(false);
                    if (receipt[0] != DeliveryReceipt || !pipe.IsMessageComplete) continue;
                }
                finally { delivered.TrySetResult(); }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException
                or UnauthorizedAccessException or InvalidOperationException)
            { /* disconnected or expired requests do not authorize a later action */ }
            finally { if (pipe.IsConnected) pipe.Disconnect(); }
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint session);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe, out uint session);
}
