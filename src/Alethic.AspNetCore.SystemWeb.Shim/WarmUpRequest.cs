using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Web;

using Alethic.AspNetCore.SystemWeb.Shim.Hosting;
using Alethic.AspNetCore.SystemWeb.Shim.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// A request of the host's own, which asks whether the application works in this AppDomain. One that ends in an error of
/// the application's is logged, and answered with a status of 500 or above.
/// </summary>
/// <remarks>
/// ASP.NET's answer alone doesn't tell: with the application's <c>customErrors</c> on, an error becomes a redirect to a
/// page that says sorry, or that page itself, with a status of 200; and nobody sees what the error was. The same goes for an
/// <c>Application_Error</c> that clears the error. One that says the request was at fault, a 404 say, goes out as it is,
/// unless ASP.NET says so of what the application itself asked for: see <see cref="StatusOf"/>.
/// </remarks>
sealed class WarmUpRequest : SystemWebWorkerRequest
{

    /// <summary>
    /// Set on the request's context as ASP.NET begins to answer it with an error, and at no other time.
    /// </summary>
    static readonly PropertyInfo answeredWithError = Internals.Property(typeof(HttpContext), "DisableCustomHttpEncoder");

    static readonly FieldInfo ownStatus = Internals.Field(typeof(HttpException), "_httpCode");

    readonly string url;
    HttpContext? context;
    Thread? thread;
    Exception? thrown;
    Exception[]? noted;
    bool completed;

    public WarmUpRequest(SystemWebRequest request, HostRequest host) :
        base(request, host)
    {
        url = request.RawUrl;
    }

    public override void Process()
    {
        thread = Thread.CurrentThread;
        AppDomain.CurrentDomain.FirstChanceException += OnException;
        try
        {
            base.Process();
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= OnException;
        }
    }

    bool HasFailed => context != null && (bool)answeredWithError.GetValue(context);

    /// <summary>
    /// Keeps the last exception thrown on the request's way before ASP.NET answers with it. Its context has the error of
    /// a module, a handler or <c>Application_Start</c>; what fails before there is an application to run, a module that
    /// doesn't load say, ASP.NET hands to nobody.
    /// </summary>
    void OnException(object? sender, FirstChanceExceptionEventArgs e)
    {
        if (Thread.CurrentThread == thread && !HasFailed)
            thrown = e.Exception;
    }

    public override void SetEndOfSendNotification(EndOfSendNotification callback, object extraData)
    {
        context = extraData as HttpContext;
        if (context != null)
        {
            // the answer is still to be sent then, and what fails in that, an Application_PreSendRequestHeaders that asks
            // for what only IIS's integrated mode has say, ASP.NET notes as an error too, but sends the answer all the same
            context.AddOnRequestCompleted(c =>
            {
                completed = true;
                noted = c.AllErrors;
            });

            // a page rendered for this request, its host name and its browser, is no answer to a client's
            context.Response.Cache.SetNoServerCaching();
        }

        base.SetEndOfSendNotification(callback, extraData);
    }

    /// <summary>
    /// Holds the response back until the request has ended, as it may yet end in an error.
    /// </summary>
    public override void FlushResponse(bool finalFlush)
    {
        if (finalFlush)
            base.FlushResponse(finalFlush);
    }

    /// <summary>
    /// So that ASP.NET makes a flush of every asynchronous one.
    /// </summary>
    public override bool SupportsAsyncFlush => false;

    /// <summary>
    /// Nothing to close, and the response is still to come, held back as it is. ASP.NET makes no final flush after a close, so
    /// this is it.
    /// </summary>
    public override void CloseConnection() => base.FlushResponse(finalFlush: true);

    public override void EndOfRequest()
    {
        try
        {
            // the context keeps an error the application has cleared too, but isn't told of one from before there was an
            // application to run, whose end it would otherwise have heard of
            Exception[] errors = (completed ? noted : context?.AllErrors) ?? (HasFailed ? [thrown ?? new HttpException()] : []);
            var error = errors.FirstOrDefault(e => StatusOf(e) >= 500);
            if (error != null)
            {
                var status = StatusOf(error);
                SendStatus(status, HttpWorkerRequest.GetStatusDescription(status));
                HostCallbacks.Log(HostCallbacks.Error, $"The request for {url} that AppDomain {HttpRuntime.AppDomainId} was to warm up with failed: {error}");
            }
        }
        finally
        {
            base.EndOfRequest();
        }
    }

    /// <summary>
    /// The status an error names itself, or else 500: where it names none, ASP.NET goes by the error inside, and a page whose
    /// master page isn't there it answers with 404. And 500 for what ASP.NET has a 404 or 401 for, though it is the
    /// application that asked for what isn't there, or was denied it.
    /// </summary>
    static int StatusOf(Exception error)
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
