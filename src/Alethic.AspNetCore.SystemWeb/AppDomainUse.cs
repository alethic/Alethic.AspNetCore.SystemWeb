#if !NET

using System;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// How the process's applications run: any number of external ones, in AppDomains that ASP.NET creates, or one integrated
/// into the host's. Not both: ASP.NET creates AppDomains from the default one, which must then host no application itself.
/// And what has run in the default AppDomain can't be taken out of it, so it runs one application in the life of the
/// process.
/// </summary>
static class AppDomainUse
{

    static readonly object syncRoot = new object();
    static bool externals;
    static bool integrated;

    /// <summary>
    /// Says that an application is about to start, and throws if it can't beside what the process has run before.
    /// </summary>
    public static void Claim(bool asIntegrated)
    {
        lock (syncRoot)
        {
            if (integrated)
                throw new InvalidOperationException(asIntegrated
                    ? "A process starts one integrated application, once, and this one already has: start it again in a new process."
                    : "The process has started an integrated application, so it can't run another: give each its own process, or map them all with MapSystemWeb.");

            if (asIntegrated && externals)
                throw new InvalidOperationException("An integrated application must be the only classic ASP.NET application of its process, which has already started another: give each its own process, or map them all with MapSystemWeb.");

            integrated = asIntegrated;
            externals = !asIntegrated;
        }
    }

}

#endif
