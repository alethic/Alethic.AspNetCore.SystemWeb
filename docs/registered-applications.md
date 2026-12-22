# One application at several paths

Register an application once, with `AddSystemWebApplication`, and map it at each path it needs with
`MapSystemWebApplication`. It stays one application, at the root it was registered with. With every request, the host
tells it the path the browser has it at, in `X-Forwarded-*` headers, and the application uses them wherever it builds a
URL.

## When you need this

Register an application when browsers reach it at more than one path, one for each tenant say, and it must stay one
application across them.

- **A registered application is one application wherever it is mapped**: one AppDomain, one session state, one cache
  and one `Application`.
- **Two `MapSystemWeb` calls make two applications**, each with its own AppDomain, session state and cache, even where
  they name one folder.
- **If browsers reach the application at one path only, make that path its root** with `MapSystemWeb`, and nothing in
  this chapter is needed. Behind a proxy that takes part of the browser's path away, see
  [make the browser's path the root](#make-the-browsers-path-the-root).

## Register it, then map it

```csharp
// .NET 10
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSystemWebApplication("shop", "/shop", @"C:\sites\shop");

var app = builder.Build();
app.MapSystemWebApplication("/apps/shop", "shop");
app.MapSystemWebApplication("/tenants/blue", "shop");
app.Run();
```

```csharp
// .NET Framework 4.8
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static class Program
{
    static void Main()
    {
        new WebHostBuilder()
            .UseKestrel()
            .UseUrls("http://localhost:5000")
            .ConfigureLogging(logging => logging.AddConsole())
            .ConfigureServices(services => services.AddSystemWebApplication("shop", "/shop", @"C:\sites\shop"))
            .Configure(app =>
            {
                app.MapSystemWebApplication("/apps/shop", "shop");
                app.MapSystemWebApplication("/tenants/blue", "shop");
            })
            .Build()
            .Run();
    }
}
```

Each is a whole `Program.cs`, for the project files in [getting started](getting-started.md). The application, with
its root at `/shop`, answers at `/apps/shop` and at `/tenants/blue`. It answers only where it is mapped: not at `/shop`,
unless it is mapped there too.

- **`AddSystemWebApplication(name, virtualPath, physicalPath, configure)`** registers the application under a name. It
  calls `AddSystemWeb` itself. `configure` is optional, and works as it does for
  [`MapSystemWeb`](mapping.md#the-folder-and-configure).
- **`MapSystemWebApplication(path, name)`** maps it. Map it at as many paths as it needs, in branches too, in the order
  that [mapping](mapping.md#several-applications-and-their-order) gives: a nested path before its parent, and `/` last.
- **`virtualPath` is the application's root**, wherever it is mapped. It is what `Request.ApplicationPath` says, and
  what ASP.NET builds the application's URLs from. An empty path means `/`, in either call.
- **Names are case-sensitive**: `shop` and `Shop` are two applications. Paths ignore case.
- **The name and the root are checked as the application is registered.** The first mapping that requests can reach
  creates the application, runs `configure`, checks its folder and starts it. A registration that nothing maps never
  starts, and its folder is never checked.
- **The host's service provider must support keyed services.** ASP.NET Core's own does, on both targets. The host's own
  keyed services may have the same names as its applications.
- **The signatures** are in the API reference, under [`AddSystemWebApplication`](api.md#addsystemwebapplication) and
  [`MapSystemWebApplication`](api.md#mapsystemwebapplication).

What registering and mapping throw:

- `The application's name is required.` (`ArgumentException`), registering an empty name.
- `A classic ASP.NET application is registered as {name} already.` (`ArgumentException`), registering a name twice.
- `The path must start with '/' and, unless it is '/', not end with one.` (`ArgumentException`), registering or mapping
  a path such as `/shop/`.
- `No classic ASP.NET application is registered as "{name}". Call services.AddSystemWebApplication before mapping it.`
  (`InvalidOperationException`), mapping a name that isn't registered.

## What the application gets

For a browser at `https://www.example.com/apps/shop/Default.aspx?x=1`, the application above gets the request at its
own root, with four headers of the host's:

```text
GET /shop/Default.aspx?x=1
X-Forwarded-Prefix: /apps/shop
X-Forwarded-Host: www.example.com
X-Forwarded-Proto: https
X-Forwarded-For: 203.0.113.7
```

- **The request comes at the application's own root.** `Request.ApplicationPath` is `/shop`, and `Request.Path` and
  `RawUrl` start with `/shop`.
- **The host sets the four headers itself**, for every request, in place of any that the client sent: whatever their
  case, and spelled with underscores for dashes too. So the application can trust them.

| Header | Value |
| --- | --- |
| `X-Forwarded-Prefix` | the path the browser has the application at, canonical and escaped; `/` where it is mapped at `/` |
| `X-Forwarded-Host` | the request's `Host` header, when it has one |
| `X-Forwarded-Proto` | the request's scheme |
| `X-Forwarded-For` | the client's address, such as `203.0.113.7`, never `::ffff:203.0.113.7` |

- **The prefix keeps the case the browser used**, and is escaped as a URL's path is. `/%61pps/shop` comes as
  `/apps/shop`, and `/café` as `/caf%C3%A9`. Under an outer `Map`, the prefix includes the `Map`'s path.
- **The prefix is canonical**, as the request's path is, whatever middleware has set the path base to: `//example.com`,
  from a proxy's header say, comes as `/example.com`, and `/portal//./shop/` as `/portal/shop`. So it never starts with
  two slashes, which would name another host. A path base that climbs above the root, such as `/portal/../..`, gets the
  request 400.
- **The library's own redirects go to the browser's path.** These are the redirects from a folder's URL, or the
  application's, to the URL with a slash. `/apps/shop/folder` goes to `/apps/shop/folder/`.
- **The application's own redirects go out as it made them**, naming its root. `Response.Redirect("~/Default.aspx")`
  sends the browser to `/shop/Default.aspx`. The next section puts that right.
- **[Warm-up requests](recycling.md#warm-up-urls), which `Overlapped` sends, carry the headers too.** They come as from
  a browser on the host's machine at the application's root: `X-Forwarded-Prefix` is the root, such as `/shop`, and
  `X-Forwarded-For` is `127.0.0.1`. For a warm-up URL that is a path, `X-Forwarded-Host` is `localhost` and
  `X-Forwarded-Proto` is `http`; for a whole URL, they are that URL's host and scheme.

[What an application sees](the-request.md#headers) has the rest of the headers, and
[`Request.Url`](the-request.md#paths-and-urls).

## What the application must do

ASP.NET doesn't read these headers. Everything in it that builds a URL names the application's own root. So the
application uses `X-Forwarded-Prefix` itself, in links, in its output cache and in redirects.

For links, resolve `~/` against the prefix in place of the root:

```aspx
<%@ Page Language="C#" %>
<a href="<%: VirtualPathUtility.ToAbsolute("~/products.aspx", Request.Headers["X-Forwarded-Prefix"]) %>">Products</a>
```

At `/apps/shop` the link is `/apps/shop/products.aspx`, and at `/`, `/products.aspx`.

For a page in the output cache, vary the cache by the prefix. Otherwise browsers at one path get the links of another:

```aspx
<%@ Page Language="C#" %>
<%@ OutputCache Duration="60" VaryByParam="none" VaryByHeader="X-Forwarded-Prefix" %>
```

For redirects, the application's `Global.asax` can put the prefix in, in one place, while its code goes on redirecting
to `~/`:

```aspx
<%@ Application Language="C#" %>
<script runat="server">
    protected void Application_PreSendRequestHeaders(object sender, EventArgs e)
    {
        string prefix = Request.Headers["X-Forwarded-Prefix"];
        if (prefix == null || Response.RedirectLocation == null)
            return;

        Uri location, root = new Uri(Request.Url, VirtualPathUtility.AppendTrailingSlash(Request.ApplicationPath));
        if (Uri.TryCreate(Request.Url, Response.RedirectLocation, out location) && root.IsBaseOf(location))
            Response.RedirectLocation = VirtualPathUtility.AppendTrailingSlash(prefix)
                + root.MakeRelativeUri(location).OriginalString;
    }
</script>
```

At `/apps/shop`, `Response.Redirect("~/Default.aspx")` then sends the browser to `/apps/shop/Default.aspx`. This takes
in relative redirects too, and the ones ASP.NET sends to a login page and to an error page of `customErrors`. It leaves
alone a redirect out of the application.

- **What names the application's root**: redirects, the login redirect and relative ones included; `ResolveUrl`;
  `VirtualPathUtility`; site-map controls; MVC's URL helpers; `~/`; and cookies scoped to the root.
- **The host doesn't rewrite the application's URLs itself.** An application that heeds `X-Forwarded-Prefix`, as one
  behind a proxy may, puts the prefix in itself, and the host can't tell which applications do.
- **What needs nothing**: relative links, and Web Forms' form actions. ASP.NET's own session and forms cookies are for
  `/`, so they come back at every path.
- **An `UpdatePanel`'s redirect can't be put right this way.** In a partial postback, the redirect's URL is in the
  response's body by then.
- **`WebResource.axd` and `ScriptResource.axd` always name the root.** Pages that use validators or a `ScriptManager`
  need the application mapped at its own root too, such as `/shop` here.

## Make the browser's path the root

Behind a proxy that takes part of the browser's path away, register the application at the path the browser uses, and
map it at the path the proxy forwards to. The application then needs none of the changes in
[what the application must do](#what-the-application-must-do).

Say a proxy forwards `https://www.example.com/portal/shop/...` to the host as `/shop/...`, with
`X-Forwarded-Prefix: /portal`. These go in [reverse proxies'](reverse-proxies.md#net-10) `Program.cs`, in place of
`AddSystemWeb` and `MapSystemWeb`:

```csharp
// .NET 10
builder.Services.AddSystemWebApplication("shop", "/portal/shop", @"C:\sites\shop");
```

```csharp
// .NET 10
app.MapSystemWebApplication("/shop", "shop");
```

On .NET Framework 4.8, the same two calls go in reverse proxies' `ConfigureServices` and `Configure`.

- **Register the root the browser uses**, even where the proxy takes part of it away. The application's own redirects
  and URLs are then right by themselves: `Request.ApplicationPath` is `/portal/shop`, and `~/Default.aspx` is
  `/portal/shop/Default.aspx`.
- **The host must still apply the proxy's prefix**, as [reverse proxies](reverse-proxies.md) shows, for the library's
  own redirects, from a folder's URL to the one with a slash. They go to the path the request came in at. Without the
  prefix, the browser's `/portal/shop/folder` is sent to `/shop/folder/`. With it, it goes to `/portal/shop/folder/`.

## Behind a reverse proxy

The headers the application gets are made from the request as it reaches the mapping. A host behind a proxy applies the
proxy's headers first, as [reverse proxies](reverse-proxies.md) shows. The proxy's prefix then goes into the request's
`PathBase`, and the application's `X-Forwarded-Prefix` begins with it.

- **.NET 10.** `UseForwardedHeaders`, with `ForwardedHeaders.XForwardedPrefix` among its headers, moves the proxy's
  prefix into `PathBase`.
- **.NET Framework 4.8.** ASP.NET Core 2.3's `UseForwardedHeaders` knows no prefix, so the host sets `PathBase` itself,
  with the middleware that reverse proxies shows.

Behind a proxy that sends `X-Forwarded-Prefix: /portal`, with the client's host `www.example.com`, scheme `https` and
address `203.0.113.7`, an application registered at `/shop` gets these prefixes:

| Mapped at | `X-Forwarded-Prefix` |
| --- | --- |
| `/apps/shop` | `/portal/apps/shop` |
| `/` | `/portal` |

- **The request still comes at the application's own root.** For `/apps/shop/Default.aspx?x=1`, `RawUrl` is
  `/shop/Default.aspx?x=1`.
- **`Request.Url` is `https://www.example.com/shop/Default.aspx?x=1`**, with the application's
  `aspnet:UseHostHeaderForRequestUrl` on. See [reverse proxies](reverse-proxies.md#requesturl-and-the-forwarded-host).
- **`Request.UserHostAddress` is the client's**, `203.0.113.7`.
- **The proxy's prefix, a mapping and a folder may share a name.** Mapped at `/portal`, the application's
  `X-Forwarded-Prefix` is `/portal/portal`.

## `MapSystemWeb` at part of the browser's path

- **`MapSystemWeb` gets the same four headers**, made the same way, where the browser has the application at another
  path than the one it is mapped at. That is under an outer `Map`, after `UsePathBase`, or behind a proxy whose prefix
  went into `PathBase`. Mapped at `/legacy` after `app.UsePathBase("/portal")`, a request for
  `/portal/legacy/Default.aspx` reaches the application as `/legacy/Default.aspx`, with
  `X-Forwarded-Prefix: /portal/legacy`.
- **Its URLs then name its own root**, `/legacy` here, as a registered application's do. Have the application put the
  prefix in, as [what the application must do](#what-the-application-must-do) shows, or register it at the browser's
  path, as [make the browser's path the root](#make-the-browsers-path-the-root) does.
- **At its own path, it passes on the request's own `X-Forwarded-*` headers**, unchanged. The client may have sent them,
  so they can't be trusted. See [reverse proxies](reverse-proxies.md#what-the-application-sees-without-it).

## State across paths

- **One of each.** There is one session state, one cache and one `Application` across every path.
- **One session for a browser.** ASP.NET's session cookie is for `/`, so a browser keeps its session from one path to
  another.
- **Recycling** works as for any application mapped with `MapSystemWeb`. See [recycling](recycling.md).
