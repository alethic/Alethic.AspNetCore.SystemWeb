# Coming from IIS

An application runs here as it does under IIS in classic mode: ASP.NET is the same, and the host does what IIS did.
This chapter lists what differs, and what takes the place of each IIS setting and feature.

## What stays the same

- **System.Web**, as in IIS's classic mode. See [the request](the-request.md#the-classic-pipeline).
- **`<system.web>` configuration**, `Global.asax`, session state, forms authentication and compilation. See
  [web.config settings](web-config.md#settings-that-matter-here).
- **Recycling on a change** to `web.config`, `bin` or `App_Code`, by default. See [recycling](recycling.md#onchange).
- **`App_Offline.htm`**, under `OnChange`. See [recycling](recycling.md#app_offlinehtm-in-each-mode).
- **Canonical paths**: the application gets each request's path in canonical form, as IIS gets it from HTTP.sys. See
  [mapping](mapping.md#canonical-paths).
- **A client that has gone** makes the next flush throw `HttpException` with the error code `0x800704CD`, and
  **asynchronous flushes** hold no thread. See [responses](responses.md#a-client-that-has-gone).
- **Client certificates**: `Request.ClientCertificate` and the `CERT_*` server variables, as from IIS. See
  [sign-in and certificates](sign-in-and-certificates.md#what-the-application-gets-of-a-certificate).

## Classic pipeline only

ASP.NET runs its classic pipeline, as in an IIS application pool in classic mode. Nothing reads `<system.webServer>`.
Modules and handlers register in `<system.web>`, under `<httpModules>` and `<httpHandlers>`. The APIs that need IIS's
integrated pipeline throw `PlatformNotSupportedException`: `Response.Headers`, `Server.TransferRequest`,
`Response.ClientDisconnectedToken` and WebSockets among them. [The request](the-request.md#the-classic-pipeline) lists
them, with what to use instead.

## What replaces IIS's settings and features

| Under IIS | Here | See |
| --- | --- | --- |
| `<defaultDocument>` | `DefaultDocuments` | [mapping](mapping.md#folders-and-default-documents) |
| `requestFiltering`'s `hiddenSegments` | `HiddenSegments` | [mapping](mapping.md#hidden-segments) |
| `requestFiltering`'s `maxAllowedContentLength` | the server's `MaxRequestBodySize` | [request bodies](request-bodies.md#size-limits) |
| Other request filtering, IP restrictions | the host's middleware, before the mapping | [mapping](mapping.md#canonical-paths) |
| URL Rewrite | the host's middleware, such as `UseRewriter`, before the mapping | [mapping](mapping.md#beside-aspnet-core-endpoints-and-middleware) |
| `<httpErrors>` | `customErrors`, for ASP.NET's errors | [web.config settings](web-config.md#customerrors) |
| `<staticContent>`, `<clientCache>` | ASP.NET's own types and caching | [below](#static-files) |
| `<customHeaders>` | the host's middleware, before the mapping | [below](#custom-headers) |
| Dynamic and static compression | `UseResponseCompression`, untested | [responses](responses.md#middleware-in-front-of-the-mapping) |
| `<windowsAuthentication>`, `<anonymousAuthentication>` | the host signs users in | [sign-in](sign-in-and-certificates.md#who-does-what) |
| `<access sslFlags>` | the server's client certificate mode | [sign-in](sign-in-and-certificates.md#client-certificates-on-kestrel) |
| Application Initialization | `StartImmediately`, in part | [below](#application-initialization) |
| The application pool's identity | the host process's account | [sign-in](sign-in-and-certificates.md#anonymous-requests-impersonation-and-file-permissions) |
| Periodic and memory-based recycling | none: recycle on demand | [recycling](recycling.md#recycling-on-demand) |
| Overlapped recycling | `Overlapped`, which warms the new AppDomain up first | [recycling](recycling.md#overlapped) |
| Rapid-fail protection | 503 for 5 seconds after a failed start | [starting and stopping](starting-and-stopping.md#a-broken-application-after-start) |

**Request filtering and rewriting.** Middleware before the mapping sees the path as the server decoded it, not in the
canonical form the application is served at, so a check on paths there can be got round. Put rules on paths in the
application's `web.config`, which sees the canonical path: see [mapping](mapping.md#canonical-paths). Middleware that
rewrites the path has ASP.NET serve the new one, while `RawUrl` stays the URL as the client sent it, with its path made
canonical. That is tested with middleware that sets the request's path itself; `UseRewriter`, which does the same, is
untested.

**Errors.** `customErrors` covers what ASP.NET answers. The library's own 503s and 500s have no body, and whether
middleware before the mapping can replace them is untested.

### Static files

ASP.NET's `StaticFileHandler` serves static files, with the `Content-Type` from ASP.NET's own list of types. That list
lacks many of today's types: `.svg`, `.json`, `.woff`, `.woff2`, `.mp4` and `.webp`, among others, go out as
`application/octet-stream`, and `.js` as `application/x-javascript`. A file whose extension the list lacks is served all
the same, so keep files that must not be served out of the application's folder, or below one of the
[`HiddenSegments`](mapping.md#hidden-segments), such as `App_Data`. The application can set a file's type itself, in its
`Global.asax`:

```aspx
<%@ Application Language="C#" %>
<script runat="server">

    protected void Application_PostRequestHandlerExecute(object sender, EventArgs e)
    {
        string type;
        switch (Request.CurrentExecutionFilePathExtension.ToLowerInvariant())
        {
            case ".svg": type = "image/svg+xml"; break;
            case ".json": type = "application/json"; break;
            case ".woff2": type = "font/woff2"; break;
            default: return;
        }
        Response.ContentType = type;
    }

</script>
```

ASP.NET sends a static file with `Cache-Control: public`, an `Expires` a day ahead, an `ETag` and a `Last-Modified`.
That is why HTTP.sys's kernel cache must be off: see [servers](servers.md#httpsys).

### Custom headers

```csharp
app.Use((context, next) =>
{
    context.Response.Headers["X-Frame-Options"] = "DENY";
    return next();
});
app.MapSystemWeb("/", @"C:\sites\legacy");
```

These lines take the place of getting-started's `MapSystemWeb` line, on both targets: on .NET 10 after
`builder.Build()`, and on .NET Framework in `Configure`, whose lambda then needs braces: `.Configure(app => { … })`.
They need no `using` beyond [getting started's](getting-started.md#a-net-10-host). Every response from the application
then has the header, ASP.NET's own errors included. If the application sets a header of the same name, the response has
both values. The application can also add a header itself, with `Response.AppendHeader`, as under IIS.

### Application initialization

IIS's Application Initialization starts an application with the server, and can request pages to warm it up. Nothing
here does all of that:

- **`StartImmediately`**, on by default, creates the application's first AppDomain as the host starts. That runs the
  application's `PreApplicationStartMethod` and `AppInitialize` code. `Application_Start` still waits for the first
  request.
- **`WarmUpUrls`** are requested only under `Overlapped`, when a new AppDomain is about to take over from the last:
  never as the host starts.

So nothing requests a page as the host starts. A host could request one itself once it has started; that is untested.
See [starting and stopping](starting-and-stopping.md#startimmediately).

## Requests and responses

- **Anonymous requests run as the host's account**, where IIS has the one set for anonymous users. See
  [sign-in](sign-in-and-certificates.md#anonymous-requests-impersonation-and-file-permissions).
- **`AUTH_TYPE` is `NTLM` on Kestrel** for a browser that signed in with Negotiate and got NTLM, where IIS says
  `Negotiate`. See [sign-in](sign-in-and-certificates.md#what-the-application-sees).
- **Response header values must be ASCII on Kestrel.** A header with anything else is dropped, with a Warning. On .NET
  10, Kestrel can be set to send them in UTF-8. See [responses](responses.md#status-line-and-headers).
- **A request body that breaks off is an error** to whoever reads it, where `Request.InputStream` under IIS just ends
  early. See [request bodies](request-bodies.md#a-body-that-breaks-off).
- **The server's limits apply on top of ASP.NET's**: `MaxRequestBodySize` beside `maxRequestLength`, for one. See
  [request bodies](request-bodies.md#size-limits) and [servers](servers.md#server-limits-that-reach-the-application).
- **No file goes out past 2 GB.** System.Web sends larger files only under IIS: here the request fails. This is
  untested. See [responses](responses.md#files).
- **`SERVER_PROTOCOL`** is the request's own protocol, `HTTP/2` and `HTTP/3` included. See
  [the request](the-request.md#server-variables).
- **`Request.Url`** has the port the host listens on, unless the application's `aspnet:UseHostHeaderForRequestUrl` is
  on. See [reverse proxies](reverse-proxies.md#requesturl-and-the-forwarded-host).
- **`StatusDescription`** reaches HTTP/1.x clients only: HTTP/2 and HTTP/3 have no reason phrase. See
  [responses](responses.md#status-line-and-headers).
- **Behind a proxy**, the application sees the client's address and scheme only if the host's code applies the proxy's
  headers, before the mapping: nothing does by default. See [reverse proxies](reverse-proxies.md#the-rules).
- **Static files go through ASP.NET**, as every request under a mapping does. See
  [the request](the-request.md#static-files).
- **The statuses the library answers itself**, 503 and 500, have no body. See
  [troubleshooting](troubleshooting.md#requests-get-503).

## Threads

- **The limits are explicit, and the threads are there at once.** With `Threads` at `Dedicated`, the default, an
  application's requests run on dedicated threads, up to `MaxConcurrentThreads`: 100 per processor by default, at most
  500 in a 32-bit process. IIS's integrated pipeline allows 5,000 requests per processor, a limit its thread pool
  reaches only slowly. See [threads](threads.md#maxconcurrentthreads).
- **With `SystemWebThreads.ThreadPool`, pages run on the thread pool, as under IIS.** The pool is the host's. On .NET
  Framework it is the process's one pool, where a page finds `Thread.CurrentThread.IsThreadPoolThread` `true`; on
  .NET 10 it is .NET 10's, not the one that the application's own code calls `ThreadPool`, and a page finds that
  property `false`. A page that blocks holds a thread that the server needs as well, so here too the pool needs tuning:
  the application's `MinPoolThreads` gives it more threads without delay than the most pages that block at once. See
  [threads](threads.md#threadpool).
- **Dedicated threads have 512 KB of stack**, in a 64-bit process as in a 32-bit one. That is what IIS gives a thread in
  a 64-bit process, and twice what it gives in a 32-bit one. With `ThreadPool`, a page's thread has the host's default
  stack: on .NET 10, 1.5 MB, all of it committed. See [threads](threads.md#memory).
- **With `Dedicated`, a `Thread.Abort` that comes after its request has ended** lands on no other request. See
  [threads](threads.md#threadabort-responseend-and-executiontimeout).

## The process

- **There are no application pools.** One host process serves any number of applications, each in an AppDomain of its
  own. See [mapping](mapping.md#several-applications-and-their-order).
- **The process's rules hold for all its applications:**
  - one .NET Framework runtime;
  - one AppDomain created at a time, so one application's slow start-up delays the next;
  - one thread pool: `ThreadPool.SetMinThreads` in one application's `Application_Start` sets the minimum for all of
    them, as it did for every application in an application pool's process. See
    [threads](threads.md#the-net-framework-thread-pool). So does the most `MinPoolThreads` among them, for the host's
    pool ([threads](threads.md#the-thread-pools-minimum)).
- **Bitness and identity are the host's.** The application runs in the host process's bitness, as the host's account.
  Only 64-bit (x64) processes are tested. See [deployment](deployment.md#what-the-machine-needs).
- **Something must restart the host** if its process ends. See [deployment](deployment.md#running-as-a-windows-service).

## Server variables that name IIS

`SERVER_SOFTWARE` is `Alethic.AspNetCore.SystemWeb`, and `APPL_MD_PATH` is the application's app ID, never a
`/LM/W3SVC/…` path. `INSTANCE_ID` and `INSTANCE_META_PATH` are empty, as there is no IIS site to name, and so are the
variables IIS has beyond ASP.NET's own list, such as `UNENCODED_URL`. Code that branches on these takes its non-IIS
path. [The request](the-request.md#server-variables) has the full table.
