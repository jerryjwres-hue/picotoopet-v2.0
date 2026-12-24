using System.Runtime.InteropServices;

namespace PicotooPet.Desktop.Services;

// The separately launched offline review process needs only buttons and
// read-only review controls. Disable IME for its calling STA thread before its
// first Window, not for the machine, user's input profile, other applications,
// all threads, or the ordinary production GUI. The native file pickers are
// unchanged; the real local process/child watchdog still verifies their effects.
internal static class OfflineReviewInputIsolation
{
    internal static bool TryDisableCurrentUiThread()
    {
        bool success;
        try
        {
            uint threadId = GetCurrentThreadId();
            // Never pass a sentinel for all process threads. No fallback that
            // enables a text service, opens the UI on failure, or changes a
            // user keyboard/registry setting.
            success = threadId != 0 && threadId != uint.MaxValue && ImmDisableIme(threadId);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            success = false;
        }

        Console.Out.WriteLine(success
            ? "PICOTOOPET_LOCAL_REVIEW_IME=DISABLED_CURRENT_UI_THREAD"
            : "PICOTOOPET_LOCAL_REVIEW_IME=DISABLE_FAILED");
        return success;
    }

    // Microsoft documents ImmDisableIME as the current-thread API, called
    // before first top-level window creation; it replaces the deprecated
    // ImmDisableTextFrameService. Explicit System32 imports and Win32 BOOL ABI.
#pragma warning disable SYSLIB1054
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("imm32.dll", EntryPoint = "ImmDisableIME", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ImmDisableIme(uint threadId);
#pragma warning restore SYSLIB1054
}
