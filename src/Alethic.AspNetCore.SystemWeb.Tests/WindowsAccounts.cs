using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;

using Microsoft.Win32.SafeHandles;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Accounts for tests to sign in with.
/// </summary>
static class WindowsAccounts
{

    /// <summary>
    /// The name of the account the tests run under.
    /// </summary>
    public static string OwnName
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.Name;
        }
    }

    /// <summary>
    /// The account the tests run under, signed in by <paramref name="type"/>: with a primary token, as that of a process is.
    /// </summary>
    public static WindowsIdentity CreateOwn(string type)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsIdentity(identity.AccessToken.DangerousGetHandle(), type, WindowsAccountType.Normal, true);
    }

    /// <summary>
    /// Another account, signed in by <paramref name="type"/>: <c>ANONYMOUS LOGON</c>, the only one Windows gives anybody the
    /// token of. It is an impersonation token, and few files are open to it.
    /// </summary>
    public static WindowsIdentity CreateOther(string type)
    {
        if (!ImpersonateAnonymousToken(GetCurrentThread()))
            throw new Win32Exception();

        try
        {
            if (!OpenThreadToken(GetCurrentThread(), TokenAccessLevels.Query | TokenAccessLevels.Duplicate | TokenAccessLevels.Impersonate, true, out var token))
                throw new Win32Exception();

            using (token)
                return new WindowsIdentity(token.DangerousGetHandle(), type, WindowsAccountType.Normal, true);
        }
        finally
        {
            if (!RevertToSelf())
                Environment.FailFast("A test's thread can't stop impersonating: " + new Win32Exception().Message);
        }
    }

    public static string OtherName => new SecurityIdentifier(WellKnownSidType.AnonymousSid, null).Translate(typeof(NTAccount)).Value;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern IntPtr GetCurrentThread();

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool ImpersonateAnonymousToken(IntPtr thread);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool OpenThreadToken(IntPtr thread, TokenAccessLevels access, bool asProcess, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool RevertToSelf();

}
