# Alethic.AspNetCore.SystemWeb manual

Alethic.AspNetCore.SystemWeb serves classic ASP.NET (System.Web) applications from an ASP.NET Core host, on Kestrel or
HTTP.sys, in-process and without IIS, on .NET 10 and .NET Framework 4.8. This page shows how the pieces fit together,
and where in this manual to find what you need.

```csharp
// .NET 10
using System;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSystemWeb();

var app = builder.Build();
app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
app.Run();
```

That is a whole host: it serves the classic ASP.NET application in the folder `site` beside it.
[Getting started](getting-started.md) has its project file, the same host on .NET Framework 4.8, and an application to
serve.

## What it does

The host maps the application onto its ASP.NET Core pipeline at a path. Every request under that path runs through
ASP.NET's classic pipeline, in the host's own process. No IIS is involved.

- **The server** is Kestrel or HTTP.sys.
- **On .NET 10**, the library loads the .NET Framework runtime into the host's process, and System.Web runs there. One
  process, two runtimes.
- **On .NET Framework 4.8**, ASP.NET runs in the host's own runtime.

## What stays as it is

The application keeps its `web.config`, `Global.asax`, modules, handlers, session state, `bin` and `App_Code`. ASP.NET
compiles its pages and code as ever. The library writes nothing to the application's folder.

ASP.NET runs its classic pipeline, as in IIS's classic mode: modules and handlers register in `<system.web>`, and
nothing reads `<system.webServer>`. [Coming from IIS](differences-from-iis.md) has what else differs from IIS.

## The two targets at a glance

| | .NET 10 | .NET Framework 4.8 |
| --- | --- | --- |
| System.Web runs in | the .NET Framework runtime, loaded into the host's process | the host's own runtime |
| Servers | Kestrel 10, or HTTP.sys | Kestrel 2.3, or HTTP.sys |
| HTTP versions on Kestrel | HTTP/1.1, HTTP/2 and HTTP/3 | HTTP/1.x |
| Windows sign-in | ASP.NET Core's Negotiate authentication on Kestrel, or HTTP.sys | HTTP.sys |

Both targets need Windows with .NET Framework 4.8, an application in full trust, and the `systemweb` folder that
building and publishing put beside the host, deployed with it. [Getting started](getting-started.md#what-you-need) has
the list.

## The words this manual uses

- **host**: the ASP.NET Core application that serves the classic one, and its process.
- **server**: Kestrel or HTTP.sys.
- **application**: the classic ASP.NET application that the host serves.
- **application's folder**: the folder with the application's `web.config` and `bin`, which the host maps. The examples
  call it `site`.
- **AppDomain**: as in .NET Framework. ASP.NET runs each application in one of its own, as under IIS.
- **mapping, to map**: putting an application at a path of the host's pipeline, with `MapSystemWeb` or
  `MapSystemWebApplication`.
- **registered application**: one added to the host's services with `AddSystemWebApplication`, then mapped by name, at
  one path or several.
- **recycle**: an application's AppDomain replaced by another, after a change to its files, say.
- **`OnChange`, `Overlapped`, `Never`**: the values of `SystemWebRecycling`, which say what a change to the
  application's files does to its AppDomain.
- **`Dedicated`, `ThreadPool`**: the values of `SystemWebThreads`, which say what threads run an application's requests:
  dedicated threads, which run nothing else and serve all the process's applications, or the host's thread pool.
- **warm-up URLs**: what a new AppDomain is asked for under `Overlapped`, before it takes over: the option
  `WarmUpUrls`.
- **request values**: values the host gives each request, which the application finds in `HttpContext.Items`: the
  option `RequestValues`.
- **application values**: values the host gives the application, which it finds in its AppDomain's data: the option
  `ApplicationValues`.
- **`systemweb` folder**: the folder beside the host that holds the library's .NET Framework assembly.
- **app ID**: ASP.NET's ID for the application. The library makes it from the application's folder and path, so it
  stays the same through every recycle and restart.
- **the .NET Framework side**: the part of the library that runs on .NET Framework, where ASP.NET does. Its file and
  its log category are named `Alethic.AspNetCore.SystemWeb.Shim`.

## How the manual is organized

**Start**

- [Getting started](getting-started.md): from nothing to a classic page served by your host, on either target.

**Hosting an application**

- [Mapping an application](mapping.md): paths, several applications and their order, and what a mapping answers by
  itself.
- [One application at several paths](registered-applications.md): registering an application by name, and what it
  must do about the paths it is served at.
- [Recycling](recycling.md): what a change to the application's files does, and choosing between `OnChange`,
  `Overlapped` and `Never`.
- [Starting, failing and stopping](starting-and-stopping.md): when the application starts, what happens if it can't,
  and how it stops with the host.
- [Servers: Kestrel and HTTP.sys](servers.md): choosing the server and setting it up on each target, and which of its
  settings reach the application.
- [Behind a reverse proxy](reverse-proxies.md): a host behind ARR, nginx or a load balancer, and what the application
  then needs to see the client's address, scheme and host.

**What the application sees**

- [What an application sees](the-request.md): the request, server variables and state, and where they differ from IIS.
- [Windows sign-in and client certificates](sign-in-and-certificates.md): how Windows users sign in, and how a client
  certificate reaches the application.
- [Request bodies](request-bodies.md): how a body reaches the application, its limits, and clients that are slow or
  break off.
- [Responses](responses.md): how a response reaches the client, with flushing, files and disconnects, and its limits.
- [Threads and concurrency](threads.md): how many requests run at once, what waits, how to tune it, and choosing between
  `Dedicated` and `ThreadPool`.
- [Values from the host](values.md): what the host knows of a request, such as the user it signed in, given to the
  application's pages in `HttpContext.Items`; and what it knows of the application, given to it as its AppDomain's data.

**Running it**

- [Deployment](deployment.md): what to ship, what the machine needs, and how to update a running application.
- [Logging](logging.md): what the library logs, under which categories, and how to see it on each target.
- [Troubleshooting](troubleshooting.md): what a symptom or a message means, and how to fix it.

**Reference**

- [Coming from IIS](differences-from-iis.md): what is different from IIS, and what replaces each IIS feature.
- [web.config settings](web-config.md): which settings the library reads, honours, changes or ignores.
- [API reference](api.md): each public method and option, its default, and when it fails.

Where to start, for some common tasks:

- **Serve an application from a new host:** [Getting started](getting-started.md). Coming from IIS, read
  [Coming from IIS](differences-from-iis.md) next.
- **Sign Windows users in:** [Who does what](sign-in-and-certificates.md#who-does-what), in Windows sign-in and client
  certificates.
- **Update an application without stopping it:**
  [Updating a running application](deployment.md#updating-a-running-application), with
  [`Overlapped`](recycling.md#overlapped).
- **Find out why requests fail or wait:** [Troubleshooting](troubleshooting.md).

## The sample

[`src/Alethic.AspNetCore.SystemWeb.Sample`](../src/Alethic.AspNetCore.SystemWeb.Sample) builds for both targets from one
`Program.cs`, and serves a small Web Forms application. It refers to the library's project, not the package, and
imports the package's props file by path. A host that uses the package needs neither.

## For maintainers

How it works, and why, is in [architecture.md](architecture.md).
