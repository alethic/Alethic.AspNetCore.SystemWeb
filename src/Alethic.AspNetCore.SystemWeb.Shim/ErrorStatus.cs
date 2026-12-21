using System;
using System.IO;
using System.Reflection;
using System.Web;

using Alethic.AspNetCore.SystemWeb.Shim.Hosting;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// What status an error that ASP.NET answers a request with stands for: below 500 for one that says the request was at
/// fault, a page that isn't there say; 500 or above for a failure of the application's.
/// </summary>
static class ErrorStatus
{

    static readonly FieldInfo ownStatus = Internals.Field(typeof(HttpException), "_httpCode");

    /// <summary>
    /// The status an error names itself, or else 500: where it names none, ASP.NET goes by the error inside, and a page whose
    /// master page isn't there it answers with 404. And 500 for what ASP.NET has a 404 or 401 for, though it is the
    /// application that asked for what isn't there, or was denied it.
    /// </summary>
    public static int Of(Exception error)
    {
        // What a page throws comes inside one of these; and that, or what it throws at an asynchronous end, inside another, if
        // it has AspCompat, or is asynchronous without httpRuntime's targetFramework
        if (error is HttpException { InnerException: { } rethrown } && error.TargetSite is { Name: "End", DeclaringType.FullName: "System.Web.HttpAsyncResult" })
            error = rethrown;

        // a control, say, or a master page, that the page names in code
        var isOfThePage = error is HttpUnhandledException { InnerException: not null };
        if (isOfThePage)
            error = error.InnerException!;

        // or a file or an assembly that its constructor needs, which ASP.NET takes for the page itself
        if (error is HttpException && IsOfAspNet(error) && (isOfThePage || error.InnerException is FileNotFoundException or DirectoryNotFoundException))
            return 500;

        // httpRuntime's enable="false", which ASP.NET finds as it starts the application, but doesn't take for an error in that
        if (error is HttpException { InnerException: HttpException { TargetSite.Name: "CheckApplicationEnabled" } disabled })
            error = disabled;

        var status = error is HttpException ? (int)ownStatus.GetValue(error) : 0;
        return status is 0 or 401 ? 500 : status;
    }

    /// <summary>
    /// Whether ASP.NET threw it, rather than code of the application's.
    /// </summary>
    static bool IsOfAspNet(Exception error) => error.TargetSite?.DeclaringType?.Assembly == typeof(HttpException).Assembly;

}
