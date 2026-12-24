# What an application sees

An application sees a request much as it would under IIS in classic mode: the same paths, headers, server variables
and state. What differs is that the host's server, addresses and accounts take IIS's place, and that the APIs of IIS's
integrated pipeline throw.

## The classic pipeline

ASP.NET runs the application as IIS's classic mode does:

- **Modules and handlers** register in `<system.web>`, in `<httpModules>` and `<httpHandlers>`.
- **Nothing reads `<system.webServer>`**: see [web-config](web-config.md#not-read).
- **`HttpRuntime.UsingIntegratedPipeline`** is false.
- **`HostingEnvironment.QueueBackgroundWorkItem`** works.

These need IIS's integrated pipeline, and throw `PlatformNotSupportedException`:

- `Response.Headers`;
- `Request.Headers.Set`, `Add` and `Remove`;
- `Request.ServerVariables.Set`;
- `Response.SubStatusCode`, read or set;
- `Response.ClientDisconnectedToken`;
- `HttpContext.CurrentNotification`;
- `HttpContext.IsWebSocketRequest` and `AcceptWebSocketRequest`;
- `Server.TransferRequest`.

The exception's message is System.Web's own:

- `This operation requires IIS integrated pipeline mode.`, for most of them;
- `Operation is not supported on this platform.`, for `Request.Headers.Set`, `Add` and `Remove`, and
  `Request.ServerVariables.Set`;
- `This operation requires IIS version 7.5 or higher running in integrated pipeline mode.`, for
  `Response.ClientDisconnectedToken`.

Use these instead:

- **`Response.AppendHeader`** in place of `Response.Headers`.
- **`Response.IsClientConnected`** in place of `ClientDisconnectedToken`: see
  [responses](responses.md#a-client-that-has-gone).
- **WebSockets** have no classic form. A host could serve them itself, with ASP.NET Core's WebSockets on a path outside
  every mapping; that is untested.

## Paths and URLs

For a request to `http://www.example.com/Page.aspx/extra?x=1`, an application mapped at `/` sees:

| Property | Value |
| --- | --- |
| `Request.ApplicationPath` | `/` |
| `Request.Path` | `/Page.aspx/extra` |
| `Request.FilePath` | `/Page.aspx` |
| `Request.PathInfo` | `/extra` |
| `Request.RawUrl` | `/Page.aspx/extra?x=1` |
| `Request.Url` | `http://www.example.com/Page.aspx/extra?x=1` |

- **`ApplicationPath`** is the mapped path, or a registered application's root: see
  [registered-applications](registered-applications.md#what-the-application-gets).
- **`Path`, `FilePath`, `PathInfo` and `RawUrl`** are as under IIS.
- **Path info:** the file's path ends at the first segment with a dot in its name that is a file, or that a handler in
  `<httpHandlers>` other than the catch-all `*` matches, file or not. The rest is `PathInfo`.
  - A folder named like a handler, such as `x.ashx/`, still serves its files.
  - A slash at the end stays in `PathInfo`.
  - The path splits only below the application's path. An application mapped at `/legacy.svc/app` keeps that path
    whole, though ASP.NET has a handler for `.svc`.
- **Canonical paths:** the path the application sees is canonical. [Mapping](mapping.md#canonical-paths) says what
  that means.
- **`Request.Url`** takes its host name from the `Host` header, and its port from the port the host listens on: they
  are `SERVER_NAME` and `SERVER_PORT`. So behind a proxy it has the host's port, not the one the client used, unless
  the application sets `aspnet:UseHostHeaderForRequestUrl`: see
  [reverse-proxies](reverse-proxies.md#requesturl-and-the-forwarded-host).

## Headers

- **Every request header** the server parsed reaches the application: in `Request.Headers`, and as an `HTTP_*` server
  variable.
- **A header sent more than once** arrives once, with its values joined. How depends on the server:

  | Server | `X-Item: one` and `X-Item: two` arrive as |
  | --- | --- |
  | Kestrel, both versions | `one,two` |
  | HTTP.sys | `one, two` |

- **`Host`**, over HTTP/2 and HTTP/3, is the request's authority.
- **`Content-Length`** is the length of the body the application reads. Mostly, that is the `Content-Length` the
  client sent. Two kinds of body differ:
  - a body sent without a length: in chunks, or without a `Content-Length` over HTTP/2 or HTTP/3 (.NET 10 only);
  - a body that ASP.NET Core's request decompression has decompressed (.NET 10 only): the client's `Content-Length` is
    the compressed length.

  The read-ahead is the part of a body that the host reads before ASP.NET gets the request, 48 KB by default. If such a
  body fits in it, it arrives with its real length as `Content-Length`, and without `Transfer-Encoding`. A longer one
  arrives without a `Content-Length`: `Request.ContentLength` is then 0, and the application reads the body to its
  end. A chunked one keeps its `Transfer-Encoding`. See [request bodies](request-bodies.md#read-ahead).
- **Forwarded headers:** [reverse-proxies](reverse-proxies.md) says what a host behind a proxy applies, and
  [registered-applications](registered-applications.md#what-the-application-gets) what the host sends an application
  that the browser has at another path.

## Addresses

- **`REMOTE_ADDR`** and `Request.UserHostAddress` are the connection's remote address.
  - An IPv4 address that the server has in its IPv6 form, such as `::ffff:203.0.113.7`, arrives as IPv4.
  - When the server has no address for the connection, it is `127.0.0.1`.
- **`REMOTE_HOST`** and `Request.UserHostName` are the same address: there is no DNS lookup.
- **`Request.IsLocal`** is true for a client on a loopback address, `127.0.0.1` or `::1`.
- **Behind a proxy**, the client's address takes the proxy's place once the host has applied a trusted proxy's headers:
  see [reverse-proxies](reverse-proxies.md).
- **Behind a proxy on the same machine** whose headers the host doesn't apply, every request comes from a loopback
  address. Every request is then local, and `customErrors mode="RemoteOnly"` shows full error details to everyone.
  [Reverse-proxies](reverse-proxies.md#what-the-application-sees-without-it) has the remedy.

## Server variables

This page shows what serves the request, over what, and for whom:

```aspx
<%@ Page Language="C#" %>
<% foreach (var name in new[] { "SERVER_SOFTWARE", "SERVER_PROTOCOL", "HTTPS", "REMOTE_ADDR", "APPL_MD_PATH",
                                "AUTH_TYPE", "LOGON_USER", "CERT_SUBJECT" }) { %>
<p><%: name %> = <%: Request.ServerVariables[name] %></p>
<% } %>
```

Save it in the application's folder as `Diagnostics.aspx`, say. For a request over HTTPS and HTTP/2 on Kestrel 10, with
nobody signed in and no client certificate, it shows:

```text
SERVER_SOFTWARE = Alethic.AspNetCore.SystemWeb
SERVER_PROTOCOL = HTTP/2
HTTPS = on
REMOTE_ADDR = 203.0.113.7
APPL_MD_PATH = SystemWeb/3f2a9c1e
AUTH_TYPE =
LOGON_USER =
CERT_SUBJECT =
```

The application has these:

| Variable | Value |
| --- | --- |
| `SERVER_SOFTWARE` | `Alethic.AspNetCore.SystemWeb` |
| `SERVER_PROTOCOL` | the request's protocol, such as `HTTP/1.1`, `HTTP/2` or `HTTP/3` |
| `GATEWAY_INTERFACE` | `CGI/1.1` |
| `SERVER_NAME` | the `Host` header without its port; without a `Host` header, the server's address |
| `SERVER_PORT` | the port the host listens on |
| `HTTPS`, `SERVER_PORT_SECURE` | `on` and `1` over HTTPS; `off` and `0` otherwise |
| `LOCAL_ADDR` | the server's address for the connection |
| `REMOTE_ADDR`, `REMOTE_HOST`, `REMOTE_PORT` | the client's address and port: see [Addresses](#addresses) |
| `REQUEST_METHOD`, `QUERY_STRING`, `CONTENT_TYPE`, `CONTENT_LENGTH` | the request's, with `CONTENT_LENGTH` as in [Headers](#headers) |
| `PATH_INFO` | the whole path, such as `/Page.aspx/extra` |
| `SCRIPT_NAME`, `URL` | the file's path, such as `/Page.aspx` |
| `PATH_TRANSLATED` | the file's path in the application's folder |
| `APPL_PHYSICAL_PATH` | the application's folder |
| `APPL_MD_PATH` | the app ID, which starts with `SystemWeb/`: see [starting and stopping](starting-and-stopping.md#app-ids) |
| `HTTP_*`, `ALL_HTTP`, `ALL_RAW` | the request's headers, as in [Headers](#headers) |
| `AUTH_TYPE` | how the application's user signed in, or empty: in `Windows` mode `Negotiate` or `NTLM`, under forms authentication `Forms`. See [sign-in-and-certificates](sign-in-and-certificates.md#what-the-application-sees) |
| `AUTH_USER`, `REMOTE_USER` | the application's user, or empty: in `Windows` mode the account the host signed in, as `DOMAIN\user`; under forms authentication the user's name |
| `LOGON_USER` | the Windows account the host signed in, or empty, under forms authentication too |
| `CERT_*` | the client's certificate, or empty: see [sign-in-and-certificates](sign-in-and-certificates.md#what-the-application-gets-of-a-certificate) |
| `HTTPS_KEYSIZE`, `HTTPS_SECRETKEYSIZE`, `HTTPS_SERVER_ISSUER`, `HTTPS_SERVER_SUBJECT` | what the server tells of the connection: the table below |
| `INSTANCE_ID`, `INSTANCE_META_PATH`, `UNENCODED_URL`, and any other name | empty |

The `HTTPS_*` variables depend on the server and the protocol. Over plain HTTP they are all empty. HTTPS on HTTP.sys is
untested.

| Variable | Kestrel 10, HTTP/1.1 and HTTP/2 | Kestrel 10, HTTP/3 | Kestrel 2.3 | HTTP.sys (untested) |
| --- | --- | --- | --- | --- |
| `HTTPS_KEYSIZE` | the cipher's strength in bits, such as `256` | empty | empty | on .NET 10 as on Kestrel 10; empty on .NET Framework 4.8 |
| `HTTPS_SECRETKEYSIZE` | the size of the server certificate's key, such as `2048`; empty for keys other than RSA and ECDSA | empty | empty | empty |
| `HTTPS_SERVER_SUBJECT`, `HTTPS_SERVER_ISSUER` | the server certificate's subject and issuer, such as `CN=www.example.com` | empty | empty | empty |

`CERT_KEYSIZE`, `CERT_SECRETKEYSIZE`, `CERT_SERVER_SUBJECT` and `CERT_SERVER_ISSUER` have the same values as these.

## Code that checks for IIS

- **`SERVER_SOFTWARE`** is `Alethic.AspNetCore.SystemWeb`: it doesn't start with `Microsoft-IIS`.
- **`APPL_MD_PATH`** starts with `SystemWeb/`, not `/LM/W3SVC`.
- **`HttpRuntime.UsingIntegratedPipeline`** is false, and **`HttpRuntime.IISVersion`** is null.

Code that branches on any of these takes the path it has for a host other than IIS. Check that this path does what the
application needs.

## Context and threads

On its request's thread, a page runs as whatever account the host's middleware impersonates; by default, a task it
starts, and what it does after an `await` that goes on on another thread, run as the host's account. It has none of the
host request's `AsyncLocal` values, such as `Activity.Current`. The application's start-up runs in no request's context.
[Threads](threads.md#whose-context-a-page-runs-in) has the details.

What the host knows of a request and a page needs, such as the user its own authentication signed in, it gives the
page as a request value, in `HttpContext.Items`: see [values from the host](values.md).

## Application state, session and cache

- **Per AppDomain:** in-process session state, `HttpRuntime.Cache`, `Application` and static fields belong to the
  application's AppDomain, as under IIS. A registered application has one of each, across every path it is mapped at.
- **One at a time:** ASP.NET runs the requests of one session one at a time, as ever. Over HTTP/2, the unread bodies
  of those that wait could stall the one that runs. On .NET 10, `AddSystemWeb` widens Kestrel's connection window so
  that they don't, unless the host sets a size other than Kestrel's default: see
  [servers](servers.md#the-http2-connection-window).
- **A recycle** loses them all: see [recycling](recycling.md#what-a-recycle-loses).
- **Not covered:** session state out of process (`StateServer`, `SQLServer`), and whether `machineKey`, forms tickets
  and view state survive restarts, recycles, several hosts or a new account.

## Static files

```xml
<configuration>
    <location path="reports">
        <system.web>
            <authorization>
                <deny users="?" />
            </authorization>
        </system.web>
    </location>
</configuration>
```

This keeps every file under `reports` from anonymous users, static files included.

- **Every request under a mapping goes through ASP.NET's pipeline**, a static file's too. So ASP.NET's modules see
  static files: `<authorization>` rules and file permissions apply to them as to pages.
- **ASP.NET's `StaticFileHandler`** serves them, with an `ETag` and a `Content-Length`, and answers 304 to a client
  whose copy is current.
- **Their `Content-Type`** comes from ASP.NET's own list of types, which lacks many of today's: `.svg`, `.json` and
  `.woff2` go out as `application/octet-stream`. [Coming from IIS](differences-from-iis.md#static-files) shows how the
  application can set them.
- **On HTTP.sys**, turn the response cache off, or a changed file goes on being served as it was: see
  [servers](servers.md#httpsys).
