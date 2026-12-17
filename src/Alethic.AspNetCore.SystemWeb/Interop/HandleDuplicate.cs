using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;

using Microsoft.Win32.SafeHandles;

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// The host's own handles to what the .NET Framework side passes a handle to, for when it needs that past the call. Each
/// side then closes its own whenever it is done, whatever the other still does with its.
/// </summary>
static class HandleDuplicate
{

    const uint SameAccess = 2;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr source, IntPtr targetProcess, out IntPtr target, uint access, bool inherit, uint options);

    /// <summary>
    /// Duplicates a handle to a file.
    /// </summary>
    public static SafeFileHandle OfFile(IntPtr handle) => new SafeFileHandle(Of(handle), true);

    /// <summary>
    /// Duplicates a handle to an event.
    /// </summary>
    public static EventWaitHandle OfEvent(IntPtr handle)
    {
        var duplicate = new SafeWaitHandle(Of(handle), true);

        // an event object comes only with an event of its own, which makes way for this one
        var result = new ManualResetEvent(false);
        result.SafeWaitHandle.Dispose();
        result.SafeWaitHandle = duplicate;
        return result;
    }

    static IntPtr Of(IntPtr handle)
    {
        var process = GetCurrentProcess();
        if (!DuplicateHandle(process, handle, process, out var duplicate, 0, false, SameAccess))
            throw new Win32Exception();

        return duplicate;
    }

}
