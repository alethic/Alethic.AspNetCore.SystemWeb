# Request bodies

An application gets a request once the first 48 KB of its body have come, or all of a shorter one, and reads the rest as
the client sends it. ASP.NET's `maxRequestLength` and the server's `MaxRequestBodySize` both limit a body, and a client
that is too slow, or breaks off, makes the application's read fail.

## Read-ahead

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.UploadReadAheadSize = 0);
```

`UploadReadAheadSize` is how many bytes of a request's body the host reads before ASP.NET gets the request: 49,152 by
default, as IIS's `uploadReadAheadSize`. ASP.NET gets a shorter body whole, and the rest of a longer one as the client
sends it. The line is the same on both targets. On .NET 10 the mapping goes after `builder.Build()`; on .NET Framework,
in `Configure`.

The host reads that part without holding a thread. So a small form holds no thread while it arrives: its page runs once
the whole form is there.

- **What waits for what:** `Request.InputStream`, `Request.Form` and `Request.Files` wait for the whole body, and hold
  the request's thread meanwhile ([Threads and concurrency](threads.md#where-application-code-runs)).
  `Request.GetBufferlessInputStream()` hands the body on as it comes. An asynchronous read of it, `ReadAsync` or
  `BeginRead`, holds no thread while it waits. With `ThreadPool` on .NET 10, the request's thread belongs to .NET 10's
  thread pool, and nothing makes up for it while it waits, however fast its client: count such pages in the pool's
  minimum ([threads](threads.md#waits-for-the-client-on-net-10)).
- **`0`** lets the application answer before any of the body has come: to refuse it, say.
- **A size above every body** has each body come whole before ASP.NET gets the request. A client that sends slowly then
  holds no thread, but each body is all in memory. The host reads ahead 1 GB at most, whatever the option says.
- **A body without a length**, sent in chunks, or over HTTP/2 or HTTP/3, gets a `Content-Length` if the read-ahead holds
  all of it. A longer one has none: `Request.ContentLength` is 0, and the application reads the body to its end. See
  [the request](the-request.md#headers).
- **A negative size fails the mapping**, with an `ArgumentOutOfRangeException`: `The application's UploadReadAheadSize
  can't be negative.` Set the option in `configure`, the mapping's last argument, and only there.
- **The server's limit applies either way.** See [Size limits](#size-limits).
- **On HTTP.sys**, as on Kestrel, a body reaches the application whole and in order, whether it was sent in chunks or
  not, and however the application reads it.

## Size limits

To take bodies up to 100 MB, raise both limits. In the application's `web.config`:

```xml
<configuration>
    <system.web>
        <httpRuntime targetFramework="4.8" maxRequestLength="102400" />
    </system.web>
</configuration>
```

In the host, on .NET 10, after `CreateBuilder` in [getting-started's `Program.cs`](getting-started.md#a-net-10-host),
with `using Microsoft.AspNetCore.Hosting;` added:

```csharp
// .NET 10
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 104_857_600);
```

On .NET Framework 4.8, in place of `.UseKestrel()` in
[getting-started's `Program.cs`](getting-started.md#a-net-framework-48-host):

```csharp
// .NET Framework 4.8
.UseKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 104_857_600)
```

`maxRequestLength` counts in KB of 1,024 bytes, so 102,400 KB is 104,857,600 bytes, and the two set the same limit.

| Limit | Where | Default | A body over it gets |
| --- | --- | --- | --- |
| `maxRequestLength` | `httpRuntime`, in the application's `web.config`, in KB | 4,096 KB, which is 4 MB | 500, with ASP.NET's error page: `Maximum request length exceeded.` |
| `MaxRequestBodySize` | the server's options, in bytes | 30,000,000 bytes, about 28.6 MB | 413 |

- **Both apply.** Raise both for larger bodies.
- **A body whose `Content-Length` is over the server's limit** is refused as the host reads ahead, before ASP.NET gets
  the request. The mapping answers 413, with an empty body, as [When reading fails](#when-reading-fails) describes.
- **A body sent in chunks** says no length, so the server refuses it only once it has read past its limit:
  - if ASP.NET has the request by then, the application's read throws an `HttpException` with 413
    ([When reading fails](#when-reading-fails)), and ASP.NET's error page goes out with 413;
  - if the host is still reading ahead, which can happen with a limit of about 1 MB or less, the mapping answers 413,
    with an empty body, as above.
- **Kestrel counts a chunked body's framing** toward its limit, so a chunked body a little under the limit can be
  refused. Leave some room.
- **On HTTP.sys**, its own `MaxRequestBodySize`, 30,000,000 bytes by default, takes Kestrel's place: set it in the
  options of `UseHttpSys`. What a client over it gets is untested. See
  [servers](servers.md#server-limits-that-reach-the-application).
- **ASP.NET's limit applies when the application reads the body**, to a body sent without a length too. A body of
  exactly `maxRequestLength` KB is taken, and one byte more is refused.
- **`GetBufferlessInputStream(true)`** reads past `maxRequestLength`, which `GetBufferlessInputStream()` keeps to. The
  server's limit applies to both.
- **`maxAllowedContentLength`**, in `requestFiltering`, is not read: nothing reads `<system.webServer>`.
- **An application can answer a body over the server's limit itself**, if it looks before it reads. With
  `UploadReadAheadSize = 0`, ASP.NET gets the request before any of the body: check `Request.ContentLength`, and answer
  without reading.

### Saving a large upload as it comes

`Save.ashx`, a handler that saves the body to the application's `App_Data` folder as it comes, so that the body is
never all in memory:

```aspx
<%@ WebHandler Language="C#" Class="SaveHandler" %>

using System.IO;
using System.Web;

public class SaveHandler : IHttpHandler
{
    public bool IsReusable
    {
        get { return true; }
    }

    public void ProcessRequest(HttpContext context)
    {
        string path = context.Server.MapPath("~/App_Data/upload.bin");
        using (Stream body = context.Request.GetBufferlessInputStream())
        using (FileStream file = File.Create(path))
        {
            body.CopyTo(file);
        }

        context.Response.ContentType = "text/plain";
        context.Response.Write("Saved " + new FileInfo(path).Length + " bytes.");
    }
}
```

- **With the limits above,** it saves a body of up to 100 MB.
- **Without the `web.config` above,** a body over 4 MB gets 500 and `Maximum request length exceeded.`, as
  `GetBufferlessInputStream()` keeps to `maxRequestLength`. `GetBufferlessInputStream(true)` saves it, up to the
  server's limit.
- **`App_Data` must exist,** and the host's account must be able to write to it.
- **It holds its thread** while the client sends. An asynchronous handler that awaits its reads holds none.

## When reading fails

A read of the body that fails throws an `HttpException`, whose `GetHttpCode()` is the status that says why:

| Status | Message | Why |
| --- | --- | --- |
| 408 | `The client sends the request's body too slowly for the server, whose limit is Kestrel's MinRequestBodyDataRate.` | The server gave up on a slow client: see [Slow clients and timeouts](#slow-clients-and-timeouts). |
| 413 | `The request's body is larger than the server takes, whose limit is Kestrel's MaxRequestBodySize.` | See [Size limits](#size-limits). |
| 500 | `The server could not read the request's body. Its log has the details.` | Something other than the client or the server's limits, such as a stream that middleware put in place of the body. The host logs the Error `Reading the body of the request to {Path} failed.`, or `Reading the body of the request to {Path} for ASP.NET failed; the application's read throws HttpException 500.` |
| 400, or another status the server refuses the body with | `The client has gone, or has sent something malformed, before the end of the request's body.` | The client broke off, or sent a body the server can't read. |

- **Unless the application catches it,** ASP.NET answers with its error page and that status, as for any
  `HttpException`. A client that has gone gets nothing.
- **Where the read-ahead fails,** ASP.NET never gets the request, and the mapping answers it, with an empty body: with
  the server's own status, such as 413, 408 or 400, which the log has at Debug only, as `The body of the request to
  {Path} could not be read before ASP.NET got the request, so it is answered with {Status}.`; or with 500 for any other
  failure, which the host logs as the Error `Reading the body of the request to {Path} before ASP.NET got the request
  failed, so it is answered with 500.` Middleware in front of the mapping sees that status. On .NET 10, a request that
  its client or a request timeout has given up is the server's to answer, as for any other middleware.

[Troubleshooting](troubleshooting.md#uploads-fail) goes from what a client gets to the fix.

## A body that breaks off

A body that ends before its length, or before its last chunk, is an error to whoever reads it. Under IIS,
`Request.InputStream` would just end early, and the application would take what had come for the whole body.

- **The read throws** an `HttpException` with 400: `The client has gone, or has sent something malformed, before the
  end of the request's body.` That holds for `Request.InputStream`, for `GetBufferlessInputStream()` and for
  asynchronous reads, whether the client closed the connection or reset it.
- **A body that breaks off within the read-ahead** never reaches the application: ASP.NET never gets the request.

## What the application leaves unread

Many clients read the answer only once they have sent their whole body. So when the application answers without
reading all of the body, the host reads the rest and drops it, and the client gets its answer.

- **For how long:** up to 2 minutes after the response is complete, as under IIS, or 5 seconds once the host is
  stopping. Then the connection closes. A client that sends the rest in time keeps its connection for its next
  request. Kestrel's `MinRequestBodyDataRate` applies meanwhile, as to any read: see
  [Slow clients and timeouts](#slow-clients-and-timeouts).
- **Over HTTP/1.x only.** Over HTTP/2 and HTTP/3 the host leaves the rest to the server, and doesn't read on.
- **A read still going when the request ends,** or begun after it, throws an `InvalidOperationException`: `The request
  has ended.`
- **To give up on a client as it reads,** call `Response.Close()` before anything is flushed: the connection drops. See
  [responses](responses.md#responseclose-head-and-responses-without-a-body).
- **Read the body before a long answer.** A client that sends all of its body before it reads takes none of the answer
  meanwhile. So an application that writes a long answer while it still reads such a client's body gets stuck, after
  about 5 MB of the answer: each waits for the other. This is untested.
- **On HTTP.sys** the host reads on too. But a response there can be cut short when the application leaves part of the
  body unread. This is a known issue: read the whole body. See
  [troubleshooting](troubleshooting.md#responses-are-cut-short-on-httpsys).

## `Expect: 100-continue`

A client that sends `Expect: 100-continue` waits for the server's `100 Continue` before it sends the body. The server
sends that when the body is first read, and not once the response has started: a `100 Continue` never lands in the
middle of a response. .NET Framework's own clients, `HttpWebRequest` and those built on it, send
`Expect: 100-continue` by default with every POST that has a body.

- **With the read-ahead,** the default, the host reads the first part of the body at once, so the client is asked for
  the body at once.
- **With `UploadReadAheadSize = 0`,** the client is asked only when the application first reads, if its response
  hasn't started by then. An application that answers without reading never asks for the body. The host reads on once
  the response is complete, as for any body [left unread](#what-the-application-leaves-unread), but the client keeps
  its connection only if it sends the body all the same.
- **On HTTP.sys,** `Expect: 100-continue` is untested.

## Middleware that changes the body

```csharp
// .NET 10
using System;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRequestDecompression();
builder.Services.AddSystemWeb();

var app = builder.Build();
app.UseRequestDecompression();
app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
app.Run();
```

This is [getting-started's .NET 10 host](getting-started.md#a-net-10-host) with ASP.NET Core's request decompression
(.NET 10 only), which decompresses a body sent with `Content-Encoding: gzip`, say, before the mapping. The application
reads the body decompressed and whole.

- **Middleware that changes the body** before the mapping must change its `Content-Length` too, or remove it: ASP.NET
  reads no further than that length.
- **Request decompression needs nothing more.** The host allows for the client's `Content-Length` being the compressed
  one.
- **On HTTP.sys,** middleware that puts a stream of its own in place of the body before the mapping, as
  `EnableBuffering` does, can have responses cut short. This is a known issue: see
  [troubleshooting](troubleshooting.md#responses-are-cut-short-on-httpsys).

## Slow clients and timeouts

```csharp
// .NET 10
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MinRequestBodyDataRate =
    new MinDataRate(bytesPerSecond: 1024, gracePeriod: TimeSpan.FromSeconds(10)));
```

```csharp
// .NET Framework 4.8
.UseKestrel(kestrel => kestrel.Limits.MinRequestBodyDataRate =
    new MinDataRate(bytesPerSecond: 1024, gracePeriod: TimeSpan.FromSeconds(10)))
```

Each goes in [getting-started's `Program.cs`](getting-started.md): on .NET 10 after `CreateBuilder`, on .NET Framework
4.8 in place of `.UseKestrel()`. Both need `using System;`, `using Microsoft.AspNetCore.Hosting;` and
`using Microsoft.AspNetCore.Server.Kestrel.Core;`, which has `MinDataRate`.

Kestrel gives up on a client that sends its body more slowly than `MinRequestBodyDataRate`: 240 bytes a second by
default, after a grace period of 5 seconds. The lines above ask for 1 KB a second, after 10 seconds.

- **The rate is an average,** over the time since the body began. With the lines above, a client that sends 50 KB at
  once and then stops is given up on after about 50 seconds. At the default it would have over 3 minutes, and after
  1 MB, over an hour.
- **Within the read-ahead,** ASP.NET doesn't have the request yet: the server answers 408, with an empty body.
- **After it,** the application's read throws an `HttpException` with 408 ([When reading fails](#when-reading-fails)),
  and ASP.NET's error page goes out with 408.
- **ASP.NET's `executionTimeout`** may end a request sooner: it aborts a synchronous page or handler that has run 110
  seconds, by default, but not with `debug="true"`. See
  [threads](threads.md#threadabort-responseend-and-executiontimeout).
- **On HTTP.sys,** its own timeouts apply, in the `Timeouts` of the options of `UseHttpSys`. They are untested here.

The server's other limits are in [servers](servers.md#server-limits-that-reach-the-application), and the `httpRuntime`
settings in [web.config settings](web-config.md#httpruntime).

## HTTP/2 and HTTP/3

Kestrel speaks both on .NET 10 only. Kestrel 2.3, on .NET Framework, speaks HTTP/1.x.

- **A body without a length**, which HTTP/2 and HTTP/3 allow, as they have no chunks, reaches the application whole,
  as a chunked one does: see [Read-ahead](#read-ahead).
- **The requests of one session don't hold up each other's bodies.** ASP.NET runs them one at a time, and those that
  wait leave their bodies unread meanwhile. So `AddSystemWeb` widens Kestrel's HTTP/2 connection window, unless the
  host sets a size other than Kestrel's default. See [servers](servers.md#the-http2-connection-window).
- **The host reads on** in a body the application leaves unread over HTTP/1.x only:
  see [above](#what-the-application-leaves-unread).
