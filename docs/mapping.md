# Mapping an application

`MapSystemWeb` puts a classic ASP.NET application on the host's pipeline, at a path. The mapping takes every request
under that path, makes the path canonical, answers a few requests itself, and hands the rest to ASP.NET.

## `MapSystemWeb`

```csharp
app.MapSystemWeb("/legacy", @"C:\sites\legacy");
```

The call is the same on both targets. On .NET 10 it goes on the `WebApplication`, after `Build()`. On .NET Framework
4.8 it goes in `Configure`. It needs `using Microsoft.AspNetCore.Builder;`. [Getting started](getting-started.md) has
both hosts.

- **The arguments** are the path, the application's folder, and an optional `configure` for the application's options.
- **`AddSystemWeb` comes first**, on the host's services. `AddSystemWebApplication` calls it too. Without either, the
  mapping throws `Call services.AddSystemWeb(), or services.AddSystemWebApplication(), before mapping a classic ASP.NET
  application.` (`InvalidOperationException`).

## The path

- **It is `/`, or a path such as `/legacy`.** It starts with `/`, and doesn't end with one unless it is `/`. A path such
  as `/legacy/` throws `The path must start with '/' and, unless it is '/', not end with one.` (`ArgumentException`).
- **A path without its first `/`**, such as `legacy`, throws ASP.NET Core's own `The path in 'value' must start with
  '/'.` (`ArgumentException`), as the string becomes a `PathString`.
- **Case is ignored.** A request for `/LEGACY/Default.aspx` reaches the application mapped at `/legacy`.
- **The path is the application's root.** `Request.ApplicationPath` is `/legacy`, and `~/` resolves under it. ASP.NET
  builds the application's URLs from it, so map the application at the whole path the browser uses. Under an outer
  `Map`, after `UsePathBase` or behind a proxy that takes part of the path away, see
  [`MapSystemWeb` at part of the browser's path](registered-applications.md#mapsystemweb-at-part-of-the-browsers-path).

## The folder and `configure`

```csharp
app.MapSystemWeb("/legacy", @"C:\sites\legacy", options => options.StartImmediately = false);
```

The third argument, `configure`, sets the application's options. This one turns `StartImmediately` off, so the
application starts at its first request.

- **`StartImmediately`** is on by default: the mapping creates the application's first AppDomain as it is made. See
  [starting and stopping](starting-and-stopping.md#startimmediately).
- **Each mapping has options of its own.** `PhysicalPath` is set from the folder argument first. Then `configure`
  runs, once, as the mapping is made.
- **Set the options in `configure`, and nowhere else.** [The API reference](api.md#systemwebapplicationoptions) lists
  them, and says when each is checked.
- **`configure` may set `PhysicalPath` itself**, from configuration, say, with `""` passed as the folder. The folder is
  checked once `configure` has run:
  - a `PhysicalPath` that is empty, or only white space, throws `The application's physical path is required.`
    (`ArgumentException`);
  - a folder that doesn't exist throws `The application's folder {PhysicalPath} does not exist.`
    (`DirectoryNotFoundException`). `{PhysicalPath}` is the full path, ending in a backslash.

Where a mapping's exceptions come out differs by target. See
[starting and stopping](starting-and-stopping.md#where-its-exceptions-come-out).

## Several applications, and their order

```csharp
app.MapWhen(context => string.Equals(context.Request.Host.Host, "blue.example.com", StringComparison.OrdinalIgnoreCase),
    blue => blue.MapSystemWeb("/", @"C:\sites\blue"));
app.MapSystemWeb("/legacy/admin", @"C:\sites\admin");
app.MapSystemWeb("/legacy", @"C:\sites\legacy");
app.MapSystemWeb("/", @"C:\sites\main");
```

This is the same on both targets. It needs `using System;` and `using Microsoft.AspNetCore.Builder;`.

Every request for `blue.example.com` goes to the application in `C:\sites\blue`, whatever its path. Other requests go to
the first mapping whose path they are under. `/legacy/admin/...` goes to `admin`, the rest of `/legacy/...` to
`legacy`, and everything else to `main`.

- **A mapping takes every request under its path.** ASP.NET answers them all, 404s included. Middleware added after the
  mapping sees none of them.
- **Map a nested path before its parent, and `/` last.** A mapping at or under the path of one made before it could get
  no request, so it is refused, ignoring case:
  `No request could reach the classic ASP.NET application at {path}: the one at {earlier}, mapped before it, takes
  every request under {earlier}. Map each path once, a nested path before its parent, and / last.`
  (`InvalidOperationException`).
- **A refused mapping starts nothing:** it is refused before `configure` runs. See
  [starting and stopping](starting-and-stopping.md#what-a-mapping-does-in-order).
- **In a branch, only the parent's `/` is checked.** A mapping in a `Map`, `MapWhen` or `UseWhen` branch is refused if
  the parent mapped `/` before it made the branch. The parent's other mappings aren't checked, so make a branch before
  the parent maps a path that the branch also serves, as `blue` is made above.
- **Branches by host name may each map `/`**, as `blue` does above.
- **Compare host names ignoring case.** ASP.NET Core's `HostString` keeps the case the client sent. With an ordinal
  comparison, a request for `Blue.Example.com` would fall through to the next mapping.
- **Each mapping is an application of its own**, with its own AppDomain, even where two mappings name one folder. In
  its AppDomain, an application has its own `bin`, configuration, session state, cache and static fields. To serve one
  application at several paths, see [one application at several paths](registered-applications.md).
- **A process creates one AppDomain at a time**, for all its applications: a second waits until the first has been
  created, whichever applications they are for. So one application's slow start-up code, in a
  `PreApplicationStartMethod` or `AppInitialize`, delays every other application whose AppDomain is to be created
  meanwhile: at the host's start ([`StartImmediately`](starting-and-stopping.md#startimmediately)), at a first request,
  or at a recycle ([`Overlapped`](recycling.md#overlapped)).
- **Not covered:** how many applications one process can hold, and what each costs in memory and start-up time. The
  host may map any number, but these have not been measured. Each AppDomain loads its own copy of what its application
  uses, and threads that wait in pages count against the process's memory too
  ([Threads and concurrency](threads.md#memory)).

## Beside ASP.NET Core endpoints and middleware

```csharp
// .NET 10
app.MapGet("/health", () => "ok");
app.UseRouting();
app.UseEndpoints(_ => { });
app.MapSystemWeb("/", @"C:\sites\legacy");
```

`/health` answers `ok`, and every other request goes to the application.

- **Endpoints (.NET 10 only).** A `WebApplication` runs its endpoints after all its middleware, the mapping included,
  unless the host calls `UseRouting` and `UseEndpoints` itself. So endpoints under a mapped path answer only if
  `app.UseRouting()` and `app.UseEndpoints(_ => { })` come before the mapping. With `/` mapped, that is every endpoint:
  `MapGet`, controllers, Razor Pages. Without the two calls, the application gets `/health` too, and answers 404.
- **Middleware before a mapping sees every request the mapping gets.** Put there what the application's requests need
  from ASP.NET Core: authentication, forwarded headers, request timeouts.
- **A mapping is middleware, not an endpoint.** So endpoint conventions don't reach it: no `RequireAuthorization`,
  `RequireHost`, CORS or rate-limiting policy, and no endpoint metadata. Use middleware before the mapping instead, as
  [sign-in and certificates](sign-in-and-certificates.md) does, or `MapWhen` for host names, as above.
- **A fallback authorization policy does cover a mapping** on .NET 10. With `UseAuthentication()` and
  `UseAuthorization()` before the mapping, and a `FallbackPolicy` set, a request without credentials is refused: a
  mapping has no endpoint to say otherwise. See
  [sign-in and certificates](sign-in-and-certificates.md#kestrel-on-net-10-with-negotiate).

## Canonical paths

Kestrel decodes a path, but doesn't make it canonical. IIS gets its paths canonical from HTTP.sys. So a mapping makes
the path canonical itself, and the application's `web.config` rules see the path they would see under IIS.

| Sent | What changes |
| --- | --- |
| `//Page.aspx/extra?a=1` | the empty segment goes |
| `/Page.aspx%5Cextra?a=1` | `%5C` separates segments |
| `/Page.aspx%2Fextra?a=1` | `%2F` separates segments |
| `/.%5CPage.aspx/extra?a=1` | the `.` segment goes |
| `/x/..%5CPage.aspx/extra?a=1` | `..` takes the segment before it |
| `/folder%5C..%5CPage.aspx//extra?a=1` | `%5C`, `..` and an empty segment |
| `/x%2F..%5CPage.aspx%2fextra?a=1` | `%2F` in either case, `%5C` and `..` |

Each of these reaches ASP.NET as the same request. `Request.Path` is `/Page.aspx/extra`, with `FilePath` `/Page.aspx`
and `PathInfo` `/extra`. `RawUrl` is `/Page.aspx/extra?a=1`. [What an application sees](the-request.md#paths-and-urls)
has the rest of the paths and URLs it gets.

- **`\`, `%5C` and `%2F` separate segments**, as `/` does. Empty and `.` segments go, and `..` takes the segment before
  it.
- **The request is served at the canonical path.** `RawUrl` is the URL as the client sent it, with its path made
  canonical, even where middleware before the mapping has rewritten the path.
- **The mapping that took the request serves it**, even where the canonical path is under another mapping's path.
- **Beside a percent sign of the client's own, `%2F` stays as it is.** Where the URL as sent has `%25`, or a `%` that
  begins no escape, a `%2F` in it doesn't separate segments. ASP.NET then refuses the path with 400, as it refuses any
  `%` in a path: `A potentially dangerous Request.Path value was detected from the client (%).` The application's
  `requestPathInvalidCharacters` can let it through.
- **400, with no body**, for a path whose `..` climbs above the application's root, or with more than 256 slashes once
  made canonical.
- **Middleware before the mapping sees Kestrel's form of the path**, not the canonical one. So a check on paths there
  can be got round. To middleware, `/admin%5Cusers.txt` isn't under `/admin`, but the application serves it as
  `/admin/users.txt`.

Put a rule on paths in the application's `web.config`, which sees the canonical path:

```xml
<configuration>
    <location path="admin">
        <system.web>
            <authorization>
                <deny users="?" />
            </authorization>
        </system.web>
    </location>
</configuration>
```

ASP.NET then refuses anonymous requests for `/admin/users.txt`, `/admin%5Cusers.txt`, `//admin/users.txt` and
`/x/..%5Cadmin/users.txt` alike.

## Folders and default documents

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.DefaultDocuments.Insert(0, "Home.aspx"));
```

A request for `/` then gets `Home.aspx`, if the folder has one, before `Default.aspx`.

- **A folder's URL, ending in `/`, gets its default document**: the first in `DefaultDocuments` whose file is in the
  folder. The list starts as `Default.aspx`, `Default.htm`, `index.htm`, `index.html`.
- **`Request.Path` names the document, and `RawUrl` keeps the folder's URL.** For `/` above, they are `/Home.aspx` and
  `/`.
- **`<defaultDocument>` in `web.config` isn't read.** Set the list here.
- **Change the list in place,** in `configure`: `Insert` or `Add` a document, `Remove` one, or `Clear()` the list
  first. It can't be replaced with another.
- **A folder's URL without its slash gets 301**, to the URL with one, and so does the application's own URL: `/legacy`
  goes to `/legacy/`. The query is kept: `/folder?x=1` goes to `/folder/?x=1`. The folder's name is escaped: `/Über`
  goes to `/%C3%9Cber/`.
- **404 in place of a redirect that would leave the host.** That is one whose `Location` would start with `//` or `/\`,
  as a forwarded prefix can make it. See [reverse proxies](reverse-proxies.md#the-rules).

## Hidden segments

```csharp
app.MapSystemWeb("/", @"C:\sites\legacy", options => options.HiddenSegments.Add("App_Config"));
```

A request for `/App_Config/settings.xml` then gets 404, as one for `/bin/...` does.

- **404, with no body**, for a path with a hidden segment, at any depth.
  - Case is ignored.
  - The path is made canonical first, so `/x/..%5Cbin/secret.txt` is caught too.
  - So are other spellings of a folder's name that Windows takes, such as `bin.` and `bin::$INDEX_ALLOCATION`.
- **The list starts as** `bin`, `App_Code`, `App_GlobalResources`, `App_LocalResources`, `App_WebReferences`,
  `App_Data`, `App_Browsers`.
- **Change the list in place,** in `configure`, as for `DefaultDocuments`.
- **`/web.config` gets 403**, from ASP.NET itself.
- **IIS's `requestFiltering` isn't read.** Add the segments it hid to this list.

## What a mapping answers by itself

| Status | When |
| --- | --- |
| 301 | a folder's URL, or the application's own, without its slash: to the URL with one |
| 400 | a path that climbs above the application's root, or a path base, as middleware before the mapping set it, that climbs above `/`; or either with more than 256 slashes once made canonical |
| 404 | a path with a hidden segment, or a redirect to the URL with a slash that would leave the host |
| 503 | no AppDomain for the request: none yet, backing off after a failure, the wait queue full, or the host stopping |
| 500 | an AppDomain couldn't be created: the request that tried gets 500, and the others 503 for 5 seconds after it |
| 500 | the request couldn't be handed to the application |

- **None of them has a body**, and none has a `Retry-After`.
- **An AppDomain that couldn't be created** is logged, at Error: `Creating the ASP.NET AppDomain for {VirtualPath} at
  {PhysicalPath} failed; requests get 503 for the next {Seconds} s.` After that time, a request tries again.
- **A request that couldn't be handed over** is logged, at Error: `The request to {Path} could not be handed to the
  ASP.NET application for {VirtualPath} at {PhysicalPath}; it is answered with 500.`
- **408 and 413 come from the server**, not the mapping. See [request bodies](request-bodies.md#size-limits).

[Troubleshooting](troubleshooting.md#requests-get-503) says what to look for when requests get 503, or
[500 with an empty body](troubleshooting.md#500-with-an-empty-body). [Threads](threads.md#the-wait-queue) has the wait
queue.

## The application's identity

Each application gets an app ID from its folder and path, which stays the same across recycles and restarts of the
host, so ASP.NET reuses what it compiled for the application. See
[starting and stopping](starting-and-stopping.md#app-ids) and [deployment](deployment.md#compiled-output-and-app-ids).
