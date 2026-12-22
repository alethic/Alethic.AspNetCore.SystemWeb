using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Web;

using Alethic.AspNetCore.SystemWeb.Shim.Interop;

using Microsoft.Win32.SafeHandles;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// The Windows account ASP.NET takes a request to come from: the one it impersonates, if the application has it do so, and
/// whose access to a file it checks.
/// </summary>
sealed class RequestUser : IDisposable
{

    const uint MaximumAllowed = 0x02000000;
    const int SecurityDelegation = 3;
    const int TokenImpersonation = 2;

    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)]
    static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out SafeAccessTokenHandle duplicate);

    // a thread abort that cuts it short isn't kept, as by default it would be, for every request after: ASP.NET aborts a
    // request that runs too long, wherever it is, and the next asks again
    static readonly Lazy<RequestUser?> host = new Lazy<RequestUser?>(CreateHost, LazyThreadSafetyMode.PublicationOnly);

    /// <summary>
    /// The host's own account, for a request nobody signed in with, as IIS has that of the application pool. Or <c>null</c>
    /// if Windows doesn't give its token away, which the log then has.
    /// </summary>
    public static RequestUser? Host => host.Value;

    static RequestUser? CreateHost()
    {
        try
        {
            // the process's, even while the thread impersonates another
            using (WindowsIdentity.Impersonate(IntPtr.Zero))
            using (var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate))
                return new RequestUser(identity.Token);
        }
        catch (Exception e) when (e is not ThreadAbortException)
        {
            // the message built inside the guard, out of memory included
            try
            {
                HostCallbacks.Log(HostCallbacks.Warning, LogEvents.NoAnonymousAccount, HostCallbacks.Token, $"ASP.NET AppDomain {HttpRuntime.AppDomainId} gets no account for requests without a signed-in user.", e);
            }
            catch
            {

            }

            return null;
        }
    }

    readonly WindowsIdentity identity;

    /// <summary>
    /// Takes a token over by a handle of its own, so that whoever's <paramref name="token"/> it is may close that. A primary
    /// token, which no thread can impersonate, is made one that can be.
    /// </summary>
    public RequestUser(IntPtr token)
    {
        identity = new WindowsIdentity(token);
        if (identity.ImpersonationLevel != TokenImpersonationLevel.None)
            return;

        using (identity)
        {
            if (!DuplicateTokenEx(identity.Token, MaximumAllowed, IntPtr.Zero, SecurityDelegation, TokenImpersonation, out var duplicate))
                throw new Win32Exception();

            using (duplicate)
                identity = new WindowsIdentity(duplicate.DangerousGetHandle());
        }
    }

    /// <summary>
    /// A handle to the token, closed with this object.
    /// </summary>
    public IntPtr Token => identity.Token;

    /// <summary>
    /// The account's name, as in <c>DOMAIN\user</c>, or its SID if Windows can't tell the name just now, or has none for it.
    /// </summary>
    public string Name
    {
        get
        {
            try
            {
                return identity.Name;
            }
            catch (SystemException)
            {
                return identity.User.Value;
            }
        }
    }

    public void Dispose() => identity.Dispose();

}
