using System;
using System.Collections;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Web;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// Has ASP.NET's output cache look at the files of a response before it sends the response again, in an application whose
/// files ASP.NET doesn't watch, or may stop watching while it serves (<see cref="FileChanges.Unwatched"/>).
/// </summary>
/// <remarks>
/// The cache keeps a response that sends a file, as every static file's is, as the file's path and length, not its bytes,
/// and counts on being told when the file changes. Not told, it would send a changed file cut to its old length, or end
/// short of it, for as long as the response stays cached: a day, for a static file. A response without a file goes
/// out as it was, whole; how long it stays in the cache is the application's business. Which responses the cache takes, and
/// which requests it answers, stays as it is without this module, but for what follows from a changed file.
/// </remarks>
public sealed class UnwatchedFilesModule : IHttpModule
{

    /// <summary>
    /// The output cache's own provider. Any other is the application's, and can't keep a check along with a response.
    /// </summary>
    const string OwnProvider = "AspNetInternalProvider";

    static readonly PropertyInfo hasCachePolicy = Internals.Property(typeof(HttpResponse), "HasCachePolicy");
    static readonly MethodInfo hasExpirationPolicy = Internals.Method(typeof(HttpCachePolicy), "HasExpirationPolicy");
    static readonly MethodInfo hasValidationPolicy = Internals.Method(typeof(HttpCachePolicy), "HasValidationPolicy");
    static readonly FieldInfo fileDependencies = Internals.Field(typeof(HttpResponse), "_fileDependencyList");
    static readonly MethodInfo getDependencies = Internals.Method(fileDependencies.FieldType, "GetDependencies");
    static readonly FieldInfo writer = Internals.Field(typeof(HttpResponse), "_httpWriter");
    static readonly MethodInfo getBufferedLength = Internals.Method(writer.FieldType, "GetBufferedLength");
    static readonly FieldInfo buffers = Internals.Field(writer.FieldType, "_buffers");
    static readonly Type fileElement = Internals.Type("System.Web.HttpFileResponseElement");
    static readonly PropertyInfo fileName = Internals.Property(fileElement, "FileName");

    // the last event before the cache takes the response, and before a filter reads the file
    public void Init(HttpApplication context) => context.PostReleaseRequestState += (s, e) => CheckFiles((HttpApplication)s);

    public void Dispose()
    {

    }

    /// <summary>
    /// Has the cache, if it is to take the request's response, look at the response's files on every later request for it.
    /// </summary>
    static void CheckFiles(HttpApplication application)
    {
        // asked first, as Cache makes a policy for a response that has none, which can change its headers
        var response = application.Response;
        if (!(bool)hasCachePolicy.GetValue(response) || !IsForServer(response.Cache.GetCacheability()))
            return;

        // One without an expiry or a check of its own the cache doesn't take; given a check, it would, and keep it for good
        var policy = response.Cache;
        var hasCheck = (bool)Internals.Invoke(hasValidationPolicy, policy)!;
        if (!hasCheck && !(bool)Internals.Invoke(hasExpirationPolicy, policy)!)
            return;

        var files = FilesOf(response).Select(path => new FileState(path)).ToArray();
        if (files.Length == 0)
            return;

        if (application.GetOutputCacheProviderName(application.Context) == OwnProvider && files.All(f => f.IsKnown))
            policy.AddValidationCallback(Validate, (files, hasCheck ? (DateTime?)null : application.Context.Timestamp.ToUniversalTime()));
        else
            policy.SetNoServerCaching();
    }

    static bool IsForServer(HttpCacheability cacheability) => cacheability is HttpCacheability.Public or HttpCacheability.Server or HttpCacheability.ServerAndPrivate;

    /// <summary>
    /// The files to look at: those the response sends, and those it says it depends on. None if it sends no file, unless it
    /// sends nothing at all, as an empty static file's response does.
    /// </summary>
    static string[] FilesOf(HttpResponse response)
    {
        var output = writer.GetValue(response);
        var sent = ((IEnumerable)buffers.GetValue(output)).Cast<object>().Where(fileElement.IsInstanceOfType).Select(e => (string)fileName.GetValue(e)).ToArray();
        if (sent.Length == 0 && (long)Internals.Invoke(getBufferedLength, output)! > 0)
            return sent;

        var dependencies = Internals.Invoke(getDependencies, fileDependencies.GetValue(response)) as string[] ?? [];
        return sent.Union(dependencies, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// Called for a later request, with the response's files as they were, and, if this is its only check, when it was made.
    /// </summary>
    static void Validate(HttpContext context, object data, ref HttpValidationStatus status)
    {
        var (files, made) = ((FileState[], DateTime?))data;
        if (FileChanges.Unwatched && !files.All(f => f.IsUnchanged))
            status = HttpValidationStatus.Invalid;
        else if (made != null && IsRefused(context, made.Value))
            status = HttpValidationStatus.IgnoreThisRequest;
    }

    /// <summary>
    /// Whether the client says that a response from a cache, or one made when this was, won't do. ASP.NET heeds that only
    /// for a response without a check, and so no longer does for one whose only check is this module's.
    /// </summary>
    static bool IsRefused(HttpContext context, DateTime made)
    {
        foreach (var directive in Directives(context, "Cache-Control"))
        {
            // min-fresh wants it to last for a while yet, which this doesn't know; the handler's answer will do for it
            if (directive is "no-cache" or "no-store" || directive.StartsWith("min-fresh=", StringComparison.Ordinal))
                return true;

            if (directive.StartsWith("max-age=", StringComparison.Ordinal) &&
                int.TryParse(directive.Substring("max-age=".Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) &&
                seconds >= 0 && (context.Timestamp.ToUniversalTime() - made).TotalSeconds >= seconds)
                return true;
        }

        return Directives(context, "Pragma").Contains("no-cache");
    }

    static string[] Directives(HttpContext context, string header) => (context.Request.Headers[header] ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries);

}
