# Servers: Kestrel and HTTP.sys

Use Kestrel, unless Windows users must sign in on .NET Framework 4.8: there only HTTP.sys can sign them in. Set the
server up as in any ASP.NET Core host. Its protocols, HTTPS, limits and addresses reach the application, and so do the
users it signs in and the certificates it asks for.

## Choosing

| Server | Target | HTTP versions | Windows sign-in |
| --- | --- | --- | --- |
| Kestrel 10 | .NET 10 | 1.1, 2 and 3 | Negotiate, with ASP.NET Core's handler |
| Kestrel 2.3 | .NET Framework 4.8 | 1.x | none |
| HTTP.sys | both | 1.1; 2 and 3 untested | Negotiate and NTLM, by HTTP.sys itself |

- **Kestrel** is tested with and without TLS, over every HTTP version it speaks.
- **HTTP.sys** is tested over plain HTTP/1.1: applications get their request bodies, send their responses, flush and
  serve static files on it as they do on Kestrel, and Windows users sign in. TLS, HTTP/2 and HTTP/3 on HTTP.sys are
  untested. It also has a known issue that can cut responses short ([below](#httpsys)).
- **Windows sign-in** on each server is in [Windows sign-in and client certificates](sign-in-and-certificates.md).

## Kestrel on .NET 10

This `Program.cs` serves HTTP/1.1, HTTP/2 and HTTP/3 over HTTPS on port 443, with a certificate from the machine's
store:

```csharp
// .NET 10
using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(443, listen =>
{
    listen.Protocols = HttpProtocols.Http1AndHttp2AndHttp3;
    listen.UseHttps(StoreName.My, "www.example.com", allowInvalid: false, StoreLocation.LocalMachine);
}));
builder.Services.AddSystemWeb();

var app = builder.Build();
app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
app.Run();
```

It is the host of [A .NET 10 host](getting-started.md#a-net-10-host), with a listener, and builds with that section's
project file. The certificate is found in the store by its subject, so no secret appears in code.

- **HTTPS, HTTP/2 and HTTP/3** all reach the application. HTTP/2 also works without TLS, on a listener whose
  `Protocols` is `HttpProtocols.Http2`.
- **HTTP/3** needs a version of Windows that has QUIC (`QuicListener.IsSupported`).
- **`WebApplication.CreateSlimBuilder`** leaves QUIC out: call `builder.WebHost.UseQuic()` for HTTP/3.
  `WebApplication.CreateBuilder` has it.
- **The application learns** whether the request came over HTTPS, and its protocol. Over HTTP/1.1 and HTTP/2 it also
  learns the cipher's strength, and the server certificate's subject and issuer; over HTTP/3 it doesn't. See
  [Server variables](the-request.md#server-variables).
- **`UnsafePreferInlineScheduling`,** in the options of `UseSockets`, fails the mapping of an application with
  [`ThreadPool`](threads.md#threadpool), as the host starts, with an `InvalidOperationException`: `The ASP.NET
  application for {VirtualPath} can't have its Threads at ThreadPool, as Kestrel's sockets have
  UnsafePreferInlineScheduling on: its pages would run on the threads that read their requests, and one that waits for
  more of its request's body would wait for the thread it holds. Leave UnsafePreferInlineScheduling off, or the
  application's Threads at Dedicated.` With `Dedicated`, the default, it is allowed. See [Inline
  scheduling](threads.md#inline-scheduling).

### The HTTP/2 connection window

`AddSystemWeb` widens HTTP/2's connection window (.NET 10 only).

- **Why:** ASP.NET runs the requests of one session one at a time. While one runs, the others wait with their bodies
  unread. With Kestrel's own window of 1 MB, those bodies would fill it and stall the request that runs.
- **What:** `AddSystemWeb` sets `Limits.Http2.InitialConnectionWindowSize` to 2 × `MaxStreamsPerConnection` ×
  `InitialStreamWindowSize`, and to at most `int.MaxValue`. With Kestrel's defaults, 100 streams of 768 KB, that is
  150 MB. Each request's own window still bounds what it may send unread, so a connection holds at most 75 MB of unread
  bodies.
- **When:** only while the window is Kestrel's default. A host that sets a size other than Kestrel's default keeps its
  own.
- **To hold less**, lower `MaxStreamsPerConnection` or `InitialStreamWindowSize`. The window follows them, though not
  below Kestrel's 1 MB.

## Kestrel 2.3 on .NET Framework

This `Program.cs` serves HTTPS on port 443, with a certificate from the machine's store:

```csharp
// .NET Framework 4.8
using System;
using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static class Program
{
    static void Main()
    {
        var site = Path.Combine(AppContext.BaseDirectory, "site");

        new WebHostBuilder()
            .UseKestrel(kestrel => kestrel.Listen(IPAddress.Any, 443, listen =>
                listen.UseHttps(StoreName.My, "www.example.com", allowInvalid: false, StoreLocation.LocalMachine)))
            .ConfigureLogging(logging => logging.AddConsole())
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app => app.MapSystemWeb("/", site))
            .Build()
            .Run();
    }
}
```

It is the host of [A .NET Framework 4.8 host](getting-started.md#a-net-framework-48-host), with a listener given to
`UseKestrel` in place of `UseUrls`. Kestrel 2.3 and its HTTPS come with the library's package, so the project file is
the same.

- **HTTP/1.x only**, with or without TLS.
- **No TLS details:** the application learns that a request came over HTTPS, but the `HTTPS_*` server variables are
  empty, and so are `CERT_KEYSIZE`, `CERT_SECRETKEYSIZE`, `CERT_SERVER_SUBJECT` and `CERT_SERVER_ISSUER`, which copy
  them. See [Server variables](the-request.md#server-variables).
- **A busy host:** Kestrel 2.3 may reset a connection while its thread pool is too busy to see a response go out within
  5 seconds, as when applications start. Setting `Limits.MinResponseDataRate` to `null` stops that, and leaves the host
  with no protection from clients that read slowly. See
  [Troubleshooting](troubleshooting.md#connections-are-reset-while-the-host-is-busy). With `ThreadPool`, pages that
  block may keep the pool that busy too, which is untested: if they do, raise
  [`MinPoolThreads`](threads.md#the-thread-pools-minimum).
- **`ApplicationSchedulingMode.Inline`** fails the mapping of an application with `ThreadPool`, as the host starts, with
  an `InvalidOperationException`: `The ASP.NET application for {VirtualPath} can't have its Threads at ThreadPool, as
  Kestrel's ApplicationSchedulingMode is Inline: its pages would run on Kestrel's I/O threads, and one that waits for
  its client to take what it writes would wait for the thread it holds. Leave ApplicationSchedulingMode at Default, or
  the application's Threads at Dedicated.` With `Dedicated`, the default, `Inline` is allowed. See [Inline
  scheduling](threads.md#inline-scheduling).

## HTTP.sys

`UseHttpSys` makes HTTP.sys the host's server:

```csharp
// .NET 10
builder.WebHost.UseHttpSys(options =>
{
    options.UrlPrefixes.Add("http://+:80/");
    options.EnableResponseCaching = false;
});
```

```csharp
// .NET Framework 4.8
new WebHostBuilder()
    .UseHttpSys(options =>
    {
        options.UrlPrefixes.Add("http://+:80/");
        options.EnableResponseCaching = false;
    })
    .ConfigureLogging(logging => logging.AddConsole())
    .ConfigureServices(services => services.AddSystemWeb())
    .Configure(app => app.MapSystemWeb("/", site))
    .Build()
    .Run();
```

Each goes in the `Program.cs` of [Getting started](getting-started.md): on .NET 10 after `CreateBuilder`, on .NET
Framework 4.8 in place of its `WebHostBuilder` chain. Both need `using Microsoft.AspNetCore.Hosting;`, which the .NET
Framework one already has.

**The package.** HTTP.sys is part of .NET 10's shared framework. A .NET Framework host adds HTTP.sys's 2.3 package, so
its project file is:

```xml
<Project Sdk="Microsoft.NET.Sdk">

    <PropertyGroup>
        <TargetFramework>net48</TargetFramework>
        <OutputType>Exe</OutputType>
        <PlatformTarget>x64</PlatformTarget>
    </PropertyGroup>

    <ItemGroup>
        <PackageReference Include="Alethic.AspNetCore.SystemWeb" Version="*-*" />
        <PackageReference Include="Microsoft.AspNetCore.Server.HttpSys" Version="2.3.15" />
        <PackageReference Include="Microsoft.Extensions.Logging.Console" Version="8.0.1" />
    </ItemGroup>

    <!-- The classic ASP.NET application, copied beside the host. -->
    <ItemGroup>
        <Content Include="site\**\*" CopyToOutputDirectory="PreserveNewest" />
    </ItemGroup>

</Project>
```

On .NET 10 the compiler warns (CA1416) that `UseHttpSys` is for Windows only. Target `net10.0-windows` in the project
file to tell it the host is too.

- **Turn the response cache off**, on both targets: `EnableResponseCaching = false`. HTTP.sys keeps any response that
  is public and has an `Expires` header in its kernel cache, and ASP.NET gives static files both, a day ahead. Nothing
  evicts them, so a file that changes or is deleted goes on being served as it was, for up to a day.
- **URL prefixes:** a prefix with `localhost` needs no administrator. Any other, such as `http://+:80/`, needs the host
  to run as an administrator, or a URL reservation for its account, made once with `netsh http add urlacl`.
- **Known issue:** a response can be cut short when the application leaves part of the request body unread, or when
  middleware before the mapping has replaced the request body stream, as `EnableBuffering` does. Read the whole body,
  and don't replace the body stream before the mapping. See
  [Troubleshooting](troubleshooting.md#responses-are-cut-short-on-httpsys).
- **HTTPS:** of the `HTTPS_*` server variables, HTTP.sys gives the application only `HTTPS_KEYSIZE`, and only on
  .NET 10. HTTPS on HTTP.sys is untested.
- **Client certificates** reach an application on HTTP.sys through the host's middleware on .NET Framework 4.8: see
  [Client certificates on HTTP.sys](sign-in-and-certificates.md#client-certificates-on-httpsys).
- **Windows sign-in:** see [HTTP.sys, on either target](sign-in-and-certificates.md#httpsys-on-either-target).
- **`UnsafePreferInlineScheduling`** (.NET 10 only), in the options of `UseHttpSys`, is allowed. With
  [`ThreadPool`](threads.md#threadpool) a page then runs on the thread that read its request, unless the request waited
  first, and HTTP.sys reads the rest of its body by I/O of its own. That is untested under load, and not run by the
  suite. By HTTP.sys's source, the option keeps it to `MaxAccepts` requests at once, 5 per processor by default, so that
  many pages that block stop it taking others: untested.

## Server limits that reach the application

A server's limits apply on top of ASP.NET's own. Kestrel's are in `Limits`, with the same defaults on both targets:

| Limit | Default | Over it |
| --- | --- | --- |
| `MaxRequestBodySize` | 30,000,000 bytes, about 28.6 MB | the client gets 413 |
| `MinRequestBodyDataRate` | 240 bytes a second, after 5 seconds | the client gets 408 |
| `MinResponseDataRate` | 240 bytes a second, after 5 seconds | Kestrel closes the connection |
| `MaxRequestHeadersTotalSize`, `MaxRequestHeaderCount`, `MaxRequestLineSize` | 32 KB, 100 headers, 8 KB | Kestrel refuses the request |

- **On HTTP.sys**, `HttpSysOptions.MaxRequestBodySize` is also 30,000,000 bytes by default. What a client over it gets
  is untested.
- **ASP.NET's own limits**, `maxRequestLength` and `executionTimeout`, apply as well. What the application sees of each
  limit, and how to raise them, is in [Size limits](request-bodies.md#size-limits) and
  [Slow clients and timeouts](request-bodies.md#slow-clients-and-timeouts).
- **Response headers:** Kestrel's `ResponseHeaderEncodingSelector` (.NET 10 only) is in
  [Status line and headers](responses.md#status-line-and-headers).

## Addresses

- **IPv4 addresses** that the server has in their IPv6 form, such as `::ffff:203.0.113.7`, reach the application as
  IPv4: `203.0.113.7`.
- **A listener on `127.0.0.1` alone** costs a client that tries `::1` first about 2 seconds for each new connection to
  `localhost`. Listen on both, with `ListenLocalhost` or an `http://localhost:…` URL, or use `127.0.0.1` in URLs. See
  [Troubleshooting](troubleshooting.md#connections-to-localhost-take-2-seconds).
- **Behind a proxy**, the address is the proxy's until the host applies the proxy's headers: see
  [Behind a reverse proxy](reverse-proxies.md).
- **What the application sees** of addresses is in [Addresses](the-request.md#addresses).
