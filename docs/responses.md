# Responses

An application's response is buffered until the request ends or the application flushes, as under IIS, and then goes
out through the host's server. A flush waits for a client that reads slowly and throws once the client has gone, and a
response that can't go out whole never looks whole to the client.

## Buffered by default

A request that flushes nothing has its whole response in memory until it ends. Then the response goes out, with its
`Content-Length`, and the request holds no thread while the client takes it
([Threads and concurrency](threads.md#where-application-code-runs)).

## Flushing

`Stream.aspx`, a page that sends a row every tenth of a second, for a minute, as it makes them:

```aspx
<%@ Page Language="C#" Async="true" %>
<%@ Import Namespace="System.Threading.Tasks" %>
<script runat="server">
    protected void Page_Load(object sender, EventArgs e)
    {
        Response.ContentType = "text/plain";
        RegisterAsyncTask(new PageAsyncTask(SendRowsAsync));
    }

    async Task SendRowsAsync()
    {
        for (int row = 1; row <= 600; row++)
        {
            if (!Response.IsClientConnected)
                return;

            Response.Write("row " + row + "\n");
            await Response.FlushAsync();
            await Task.Delay(100);
        }
    }
</script>
```

It works the same on both targets. `RegisterAsyncTask` needs the page's `Async="true"`. Each row reaches the client as
it is flushed, and when the client goes, the page stops at its next row.

- **Flushed output reaches the client as it is flushed,** over HTTP/1.1, over HTTP/2 and HTTP/3 on .NET 10, and on
  HTTP.sys. Over HTTP/1.1, ASP.NET sends a flushed response in chunks.
- **A flush waits for a client that reads slowly,** once more than 256 KB of the response are on their way to it, until
  128 KB or less are left, and with a file over 64 KB in it, until the file has gone. So a slow client holds back the
  page that writes to it, and the host doesn't hold the rest of the response in memory. With `ThreadPool` on .NET 10,
  the page's thread belongs to .NET 10's thread pool, and nothing makes up for it while it waits, however briefly: count
  such pages in `MinPoolThreads` ([threads](threads.md#waits-for-the-client-on-net-10)).
- **`Response.SupportsAsyncFlush` is true.** `FlushAsync` and `BeginFlush` hold no thread while they wait, in an
  asynchronous handler, or in a task that a page registers with `RegisterAsyncTask`.
- **Await each flush** before writing more. What is written meanwhile is lost.

## A client that has gone

- **The next flush throws** an `HttpException`: `The remote host closed the connection. The error code is
  0x800704CD.`, as under IIS. So does a flush that was waiting for that client, unless the last of a response with a
  `Content-Length` was on its way by then: the client may have left because it has all of it, so the code after the
  flush still runs.
- **`Response.IsClientConnected` is false** once the client has gone, once the host has given up on the request
  ([below](#when-the-host-gives-up-on-a-request)), or once the response has failed. Check it in a loop that writes, as
  the page above does.
- **`Response.ClientDisconnectedToken` throws** a `PlatformNotSupportedException`, as it needs IIS's integrated
  pipeline. Use `IsClientConnected`.
- **A flush after part of the response could not be sent**, a file in it that was gone, say
  ([below](#a-response-that-cant-go-out-whole)), throws an `HttpException`: `The response can't go on, as part of it
  could not be sent: {message}`, with the cause as its inner exception. A page that streams ends by it as by
  0x800704CD.
- **Kestrel closes the connection** of a client that takes the response more slowly than its `MinResponseDataRate`:
  240 bytes a second, after a grace period of 5 seconds, by default. See
  [servers](servers.md#server-limits-that-reach-the-application).

## Files

- **Read as they go out.** `Response.TransmitFile`, `Response.WriteFile` and static files are read as they go out, not
  loaded into memory first. A file in a response that isn't flushed goes out after the request has ended, with the
  rest of the response.
- **A file on its way:** until it has gone out, a file over 64 KB can't be written to. It may be deleted, or replaced
  by another, as `File.Replace` does: the client still gets the file as it was.
- **Once the flush that sends a file has returned,** the file may change, or go.
- **Access:** a file is opened as the account the thread impersonates at that moment. If that account can't read it,
  the request fails with 500 and an empty body. See
  [sign-in](sign-in-and-certificates.md#anonymous-requests-impersonation-and-file-permissions).
- **Static files** answer a `Range` request with 206 and the part asked for, and a HEAD with their length. See
  [the request](the-request.md#static-files).
- **No file past 2 GB.** System.Web sends a file over 2 GB, or from an offset past 2 GB, only under IIS: here the
  request fails. This is untested.

## A response that can't go out whole

A response that the host can't send whole never looks whole to the client. If nothing of it had gone out yet, the
client gets 500, with an empty body. Otherwise the host aborts the connection.

- **When writing to the server fails,** the host logs the Error `Writing ASP.NET's response to {Path} failed; it is
  answered with 500.`, or, once something has gone out, the Error `Writing ASP.NET's response to {Path} failed after
  {Bytes} bytes of its body had gone out; the connection is aborted, so the client sees the response cut short.` A
  client that has gone is no failure: that is logged at Debug only, as below.
- **A file in the response** fails it the same way, with the same messages, if it has become shorter, or can't be read
  to its end, as part of it is locked, say. For a file that is gone when the response is to send it, and for any file
  of 64 KB or less, it is the .NET Framework side that finds the failure, and logs the Error instead: `The response of
  ASP.NET AppDomain {id} (host {token}) to {path} is not whole, as part of it could not be sent.`, with the reason as
  its exception. The host then adds, at Debug only, `ASP.NET could not finish its response to {Path}, ...`.
- **A `Content-Length` that the application sets** ends the response there. What comes after it is dropped, and the
  host logs the Warning `ASP.NET's response to {Path} is longer than its Content-Length says, and ends there.`
- **A response that its client cut short** is logged at Debug only: `The response to {Path} was cut short.`

## `Response.Close`, HEAD and responses without a body

- **`Response.Close()` with nothing flushed** drops the connection, as IIS resets it. The client gets nothing.
  Middleware in front of the mapping sees the status 499, so no cache keeps the response.
- **`Response.Close()` after a flush** ends the response in order: what was flushed arrives, and so does the end of the
  response. Then Kestrel 10 closes an HTTP/1.x connection, and keeps an HTTP/2 or HTTP/3 one, which other requests
  share. Kestrel 2.3 keeps the connection, and the next response on it is whole.
- **HEAD** to a page that buffers gets the page's `Content-Length`, and no body. To a page that flushes, it gets the
  head alone.
- **Statuses without a body:** a 1xx, 204, 205 or 304 goes out without a body, whatever the page writes. A 1xx or 204
  has no `Content-Length`, and a 205 has `Content-Length: 0`.

## Status line and headers

Under IIS, ASP.NET's response header values go out in UTF-8. Kestrel takes only ASCII in them. On .NET 10 it can be
told otherwise, as this host tells it:

```csharp
// .NET 10
using System;
using System.IO;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ResponseHeaderEncodingSelector = _ => Encoding.UTF8);
builder.Services.AddSystemWeb();

var app = builder.Build();
app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
app.Run();
```

This is [getting-started's .NET 10 host](getting-started.md#a-net-10-host), with Kestrel's
`ResponseHeaderEncodingSelector` (.NET 10 only) set to UTF-8. A cookie's value or a `Content-Disposition` file name with
an accent then goes out in UTF-8, as under IIS.

- **Header values must be ASCII on Kestrel** otherwise. A header with anything else in its value is dropped, and the
  rest of the response goes out. The host logs a Warning that names the header, never its value:
  `Dropped the {Header} header, which Kestrel refused, from the response to {Path}: {Reason}`. `{Reason}` is Kestrel's
  own, such as `Invalid non-ASCII or control character in header: 0x00E9` on .NET 10.
- **Kestrel 2.3, on .NET Framework, has no such setting:** there such headers are always dropped. Encode their values
  in ASCII in the application.
- **`StatusDescription`** becomes the reason phrase only if it is visible ASCII, spaces and tabs. Anything else, a line
  break or an accent, say, gets the standard phrase, such as `400 Bad Request`. The reason phrase reaches HTTP/1.x
  clients only: HTTP/2 and HTTP/3 have none.
- **A tab** in a header's value goes out. Kestrel 2.3 gets a space in its place, which a client reads the same.
- **A NUL** in a value, which ASP.NET leaves there only with `httpRuntime`'s `enableHeaderChecking="false"`, doesn't
  let the rest of the value become a header of its own: Kestrel refuses the value, and the header is dropped, as above.
- **A `Content-Length` that the application sets** ends the response there: see
  [above](#a-response-that-cant-go-out-whole).

[Troubleshooting](troubleshooting.md#a-response-header-is-missing) starts from the Warning.

## When the host gives up on a request

```csharp
// .NET 10
using System;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSystemWeb();
builder.Services.AddRequestTimeouts(options =>
    options.DefaultPolicy = new RequestTimeoutPolicy { Timeout = TimeSpan.FromSeconds(30) });

var app = builder.Build();
app.UseRequestTimeouts();
app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
app.Run();
```

This is [getting-started's .NET 10 host](getting-started.md#a-net-10-host), with ASP.NET Core's request timeouts
(.NET 10 only), which give every request 30 seconds.

Middleware that cancels `HttpContext.RequestAborted`, as request timeouts do, ends the request as a client that leaves
does: the next flush throws, `Response.IsClientConnected` is false, and a response that has begun breaks off without its
end, so that the client can't take it for whole.

- **The timeout doesn't stop the page.** A page that doesn't flush runs on to its end. With the host above, a page that
  takes 40 seconds gets 504 after 40 seconds, not 30.
- **504 only if the response hadn't begun.** One that had, such as the streaming page above, is cut off at the
  timeout.
- **The log** has ASP.NET Core's Warning `Timeout exception handled.`, with an `OperationCanceledException`:
  `ASP.NET's response was cut short.` ([below](#middleware-in-front-of-the-mapping)).
- **No timeouts while a debugger is attached:** ASP.NET Core doesn't apply them then.
- **On .NET Framework**, ASP.NET Core 2.3 has no request timeouts. Middleware of the host's own that puts a token it
  cancels in `RequestAborted` ends the request the same way.

ASP.NET's own `executionTimeout` is in [threads](threads.md#threadabort-responseend-and-executiontimeout).

## Middleware in front of the mapping

- **When a response is cut short** and nothing else shows it, the mapping throws an `OperationCanceledException`,
  `ASP.NET's response was cut short.`, to the middleware in front of it. That is how request timeouts know to answer
  504, and a cache not to keep the response. Middleware that catches exceptions sees it. On .NET 10, if the client has
  gone, `RequestAborted` has been cancelled by then, so ASP.NET Core's `UseExceptionHandler` and
  `UseDeveloperExceptionPage` don't log it as an error. They still may with `UseRequestTimeouts` behind them, which puts
  Kestrel's own token back as a timed request ends.
- **Response caching**, ASP.NET Core's `UseResponseCaching`, keeps no half response: a client that leaves in the middle
  of a response leaves nothing in the cache, and the next request gets the whole response. On .NET Framework this is
  untested.
- **`Response.Close()` with nothing flushed** shows to such middleware as 499
  ([above](#responseclose-head-and-responses-without-a-body)).
- **Response compression**, ASP.NET Core's `UseResponseCompression`, is untested, whether or not the page flushes.
