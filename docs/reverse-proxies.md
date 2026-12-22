# Behind a reverse proxy

Behind a reverse proxy, the application sees the proxy's request: the proxy's address, the scheme of its connection,
and the port the host listens on. Have the host apply what the proxy's `X-Forwarded-*` headers say, before every
mapping, and only for requests from the proxy. The application then sees the client's address, scheme and host, and
`IsLocal` and `customErrors` behave.

This chapter covers every mapping alike: `MapSystemWeb` and registered applications.
[One application at several paths](registered-applications.md#behind-a-reverse-proxy) adds what the proxy's prefix
means for an application mapped at another path than its root.

## What the application sees without it

- **`REMOTE_ADDR` and `Request.UserHostAddress`** are the proxy's address.
- **`HTTPS` and `Request.IsSecureConnection`** say whether the proxy's connection to the host is HTTPS, not the
  client's.
- **`Request.Url`** has the scheme of that connection, the host name from the `Host` header, and the port the host
  listens on.
- **`Request.IsLocal`** is true for a client on the host's machine. Behind a proxy on the same machine, every request
  is local.
- **`MapSystemWeb` at its own path passes on the `X-Forwarded-*` headers** that came with the request, unchanged.
  ASP.NET doesn't read them. An application that reads them can't trust them: any client can send them.

> **Caution:** behind a proxy on the host's machine, with its headers not applied,
> [`customErrors mode="RemoteOnly"`](web-config.md#customerrors) shows full error pages to every client.

## The rules

- **Apply only the headers the proxy sets or overwrites.** A header that it merely passes on is the client's, and the
  client then chooses the application's address, host, scheme or prefix. IIS's Application Request Routing (ARR), for
  one, sets `X-Forwarded-For` by default, and none of the other three. Leave out the headers your proxy doesn't set.
- **Trust only the proxy.** Apply the headers only to requests whose connection comes from it.
- **Take the last entry** of a header that has several: the one the proxy added.
- **A scheme is `http` or `https`**, and nothing else.
- **A prefix starts with one `/`, not two.** `//attacker.example` names another site, and an application that builds
  its redirects from `X-Forwarded-Prefix`, as
  [registered applications' `Global.asax`](registered-applications.md#what-the-application-must-do) does, would send
  them there. The prefix the library gives an application is canonical, as a request's path is, so that one comes as
  `/attacker.example`; and the library answers 404 in place of a redirect of its own that would leave the host.

## .NET 10

```csharp
// .NET 10
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSystemWeb();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    // only the headers the proxy sets or overwrites
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
        | ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedPrefix;
    options.KnownProxies.Add(IPAddress.Parse("192.0.2.10"));
    options.AllowedHosts.Add("www.example.com");
});

var app = builder.Build();
app.UseForwardedHeaders();
app.MapSystemWeb("/", @"C:\sites\legacy");
app.Run();
```

This is a whole `Program.cs`, for the project file in [getting started](getting-started.md#a-net-10-host). It applies
ASP.NET Core's own forwarded headers middleware.

- **`UseForwardedHeaders()` goes before every mapping.**
- **Name in `ForwardedHeaders` only the headers the proxy sets**, not `ForwardedHeaders.All`. `XForwardedPrefix` moves
  the proxy's prefix into the request's `PathBase`.
- **Name the proxy in `KnownProxies`**, or its network in `KnownIPNetworks`. `KnownProxies` starts with `::1`, and
  `KnownIPNetworks` with `127.0.0.0/8`, so a proxy on the host's machine needs no entry. Those stay trusted when you add
  the proxy; to trust it alone, `Clear()` both lists first.
- **With `XForwardedHost`, list in `AllowedHosts` the host names the proxy may send.** An empty list allows any.
- **The middleware takes one entry from the right** of each header, as `ForwardLimit` is 1. It takes an address with a
  port after it, without the port.
- **It checks less than [the rules](#the-rules) ask.** It takes a scheme such as `ftp`, and a prefix that starts with
  `//`. So the scheme and the prefix are safe to apply only where the proxy sets them itself: one more reason to name
  only those headers.
- **It takes away the headers it has applied**, and adds `X-Original-For`, `X-Original-Host` and `X-Original-Proto`,
  with what they replaced. So `MapSystemWeb` at its own path no longer passes on the proxy's `X-Forwarded-For`. An
  application that read it finds the client's address in `UserHostAddress` instead.

## .NET Framework 4.8

```csharp
// .NET Framework 4.8
using System;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static class Program
{
    // the proxy: the one client whose X-Forwarded-* headers are applied
    static readonly IPAddress Proxy = IPAddress.Parse("192.0.2.10");

    static void Main()
    {
        new WebHostBuilder()
            .UseKestrel()
            .ConfigureLogging(logging => logging.AddConsole())
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app =>
            {
                app.Use(ApplyForwardedHeaders); // before every mapping
                app.MapSystemWeb("/", @"C:\sites\legacy");
            })
            .Build()
            .Run();
    }

    // what the proxy says, in the headers it sets or overwrites: delete the lines of the others
    static Task ApplyForwardedHeaders(HttpContext context, Func<Task> next)
    {
        var from = context.Connection.RemoteIpAddress;
        if (from != null && from.IsIPv4MappedToIPv6)
            from = from.MapToIPv4();

        if (Proxy.Equals(from))
        {
            var request = context.Request;

            if (IPAddress.TryParse(Last(request, "X-Forwarded-For"), out var client))
                context.Connection.RemoteIpAddress = client;

            var host = Last(request, "X-Forwarded-Host");
            if (host.Length > 0)
                request.Host = new HostString(host);

            var scheme = Last(request, "X-Forwarded-Proto");
            if (scheme == "http" || scheme == "https")
                request.Scheme = scheme;

            var prefix = Last(request, "X-Forwarded-Prefix");
            if (prefix.StartsWith("/", StringComparison.Ordinal))
            {
                var pathBase = PathString.FromUriComponent(prefix);
                if (!pathBase.Value.StartsWith("//", StringComparison.Ordinal)
                    && !pathBase.Value.StartsWith("/\\", StringComparison.Ordinal))
                    request.PathBase = pathBase;
            }
        }

        return next();
    }

    // a header's last entry: the one the proxy added
    static string Last(HttpRequest request, string name) => request.Headers[name].ToString().Split(',').Last().Trim();
}
```

This is a whole `Program.cs`, for the project file in
[getting started](getting-started.md#a-net-framework-48-host). It keeps to C# 7.3.

- **ASP.NET Core 2.3's `UseForwardedHeaders` knows no prefix**, so the host applies the headers itself, in middleware
  before every mapping.
- **The middleware keeps [the rules](#the-rules).** It applies the headers only for the proxy, and takes the last
  entry of each. It takes a scheme of `http` or `https` only. It takes a prefix only if it starts with one `/` once
  decoded, so `/%2F` is refused as `//` is.
- **Delete the lines for the headers your proxy doesn't set.**
- **An IPv4 address with a port after it**, which ARR can send, doesn't parse on .NET Framework, so the middleware
  applies no address. Have the proxy send the address alone. An IPv6 address in brackets with a port parses, and the
  port is dropped.
- **It has no list of allowed host names.** It applies the host name the proxy sends.
- **It leaves the headers in place**, so `MapSystemWeb` at its own path passes them on, as they came.

On both targets, the host listens on ASP.NET Core's default address, `http://localhost:5000`, unless told otherwise,
with `ASPNETCORE_URLS` say. A proxy on another machine needs an address that it can reach.

## `Request.Url` and the forwarded host

For `Request.Url` to have the port the client used, and not the host's, set this in the application's `web.config`:

```xml
<configuration>
    <appSettings>
        <add key="aspnet:UseHostHeaderForRequestUrl" value="true" />
    </appSettings>
</configuration>
```

- **Without it,** `Request.Url` takes the forwarded scheme and host name once the host has applied them, but still the
  port the host listens on: `https://www.example.com:5000/Default.aspx`.
- **With it,** `Request.Url` takes the `Host` header whole, so the host name and port the client used:
  `https://www.example.com/Default.aspx`.

## What the application then sees

| What | Once the proxy's headers are applied |
| --- | --- |
| `REMOTE_ADDR`, `UserHostAddress` | the client's address |
| `HTTPS`, `IsSecureConnection` | `on` and `true` when the client used HTTPS |
| `Request.Url` | the client's scheme and host name; the host's port, without `aspnet:UseHostHeaderForRequestUrl` |
| `Request.IsLocal` | `false` for a client on another machine |
| `customErrors mode="RemoteOnly"` | full error pages for clients on the host's machine only |

- **A registered application, or `MapSystemWeb` at part of the browser's path**, gets the host's own `X-Forwarded-*`
  headers. Their prefix begins with the proxy's. See
  [one application at several paths](registered-applications.md#behind-a-reverse-proxy).
- **`MapSystemWeb` at its own path** gets the headers the request came with. On .NET 10, the middleware has taken away
  those it applied, and added `X-Original-*` ones. On .NET Framework 4.8, they are as the proxy sent them.

[What an application sees](the-request.md#addresses) has its addresses and
[server variables](the-request.md#server-variables) in full.

## A certificate forwarded by a proxy

A proxy that ends TLS can pass the client's certificate on in a header. Middleware before the mapping hands it to the
application, and should take it only from the proxy, as with the proxy's other headers. See
[sign-in and certificates](sign-in-and-certificates.md#a-certificate-forwarded-by-a-proxy).
