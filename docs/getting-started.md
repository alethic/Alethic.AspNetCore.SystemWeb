# Getting started

Add the package to an ASP.NET Core host, call `AddSystemWeb`, and map the application's folder with `MapSystemWeb`.
The host then serves the application's pages, on .NET 10 or on .NET Framework 4.8.

## What you need

- **A host on .NET 10 or on .NET Framework 4.8.** NuGet refuses the package to a project on an earlier .NET Framework,
  with error NU1202. A project on .NET 9 or earlier, or on .NET Standard, gets the package's .NET Framework files, with
  warning NU1701, and its build then stops: `Alethic.AspNetCore.SystemWeb is for .NET 10 and .NET Framework 4.8, not
  net9.0. NuGet has given this project the package's .NET Framework files, which can't run on it.`
- **Windows, with .NET Framework 4.8, on both targets.** System.Web runs nowhere else. On .NET 10 the library loads the
  .NET Framework runtime into the host's process to run it. On another operating system, a .NET 10 host's first mapping
  throws a `PlatformNotSupportedException`: `System.Web runs only on Windows.`
- **An application in full trust.** Partial trust isn't supported: an application whose `web.config` sets
  `<trust level="Medium" />`, say, fails to start. See [web.config settings](web-config.md#trust).
- **The host's bitness.** The application runs in the host's process, so with its bitness. Only 64-bit hosts are
  tested. On .NET Framework, set [`PlatformTarget`](#a-net-framework-48-host) to `x64`: without it, the .NET SDK
  builds the host for x86.
- **The `systemweb` folder,** which holds the library's .NET Framework side. Building and publishing the host put it
  beside the host. Deploy it with the host; see
  [what the build puts beside the host](#what-the-build-puts-beside-the-host).

The library's tests run 64-bit hosts, built from projects on `Microsoft.NET.Sdk`, that serve Web Forms applications.
These are untested:

- 32-bit and ARM64 hosts, and hosts on .NET 11;
- host projects on `Microsoft.NET.Sdk.Web` (but see [below](#a-net-10-host)), and self-contained, single-file, trimmed
  or native AOT publishing;
- Windows containers and Server Core;
- precompiled applications;
- ASP.NET MVC, Web API, WCF, ASMX web services, SignalR and OWIN applications.

## Install the package

```shell
dotnet add package Alethic.AspNetCore.SystemWeb --prerelease
```

The package's versions are pre-releases, so `dotnet add package` needs `--prerelease`. It writes the version it found
into the project file. The project files in this manual write `Version="*-*"` instead, which takes the newest version,
pre-releases included. Pin the version you have tested, as `dotnet add package` does.

- **On .NET 10**, the package needs only ASP.NET Core's shared framework.
- **On .NET Framework 4.8**, it brings ASP.NET Core 2.3's hosting and Kestrel, version 2.3.14, and
  `System.Threading.Channels`. A host that uses HTTP.sys adds `Microsoft.AspNetCore.Server.HttpSys` itself; see
  [servers](servers.md#httpsys).
- **On .NET 10, CET shadow stacks** must be off, as the .NET Framework runtime isn't compatible with them. The package
  sets `<CetCompat>false</CetCompat>` in the host's project, unless the project sets `CetCompat` itself, so there is
  nothing to do.

## A .NET 10 host

The project file:

```xml
<Project Sdk="Microsoft.NET.Sdk">

    <PropertyGroup>
        <TargetFramework>net10.0</TargetFramework>
        <OutputType>Exe</OutputType>
    </PropertyGroup>

    <ItemGroup>
        <FrameworkReference Include="Microsoft.AspNetCore.App" />
        <PackageReference Include="Alethic.AspNetCore.SystemWeb" Version="*-*" />
    </ItemGroup>

    <!-- The classic ASP.NET application, copied beside the host. -->
    <ItemGroup>
        <Content Include="site\**\*" CopyToOutputDirectory="PreserveNewest" />
    </ItemGroup>

</Project>
```

`Program.cs`:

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

`AddSystemWeb` adds the library's services. `MapSystemWeb` maps the application in the folder `site`, beside the host,
at the path `/`, so it gets every request.

The project turns on no implicit usings, so the file names its own. The library's types are in three namespaces:

| Namespace | Holds |
| --- | --- |
| `Microsoft.Extensions.DependencyInjection` | `AddSystemWeb`, `AddSystemWebApplication` |
| `Microsoft.AspNetCore.Builder` | `MapSystemWeb`, `MapSystemWebApplication` |
| `Alethic.AspNetCore.SystemWeb` | `SystemWebApplicationOptions`, `SystemWebRecycling`, `SystemWebThreads` |

A host that sets `options.Recycling = SystemWebRecycling.Overlapped`, or
`options.Threads = SystemWebThreads.ThreadPool`, needs `using Alethic.AspNetCore.SystemWeb;`.

- **Order.** A mapping takes every request under its path: map a nested path before its parent, and `/` last. See
  [mapping](mapping.md#several-applications-and-their-order).
- **Endpoints.** Endpoints under a mapped path, such as `MapGet`, controllers and Razor Pages, answer only if
  `app.UseRouting()` and `app.UseEndpoints(_ => { })` come before the mapping. With `/` mapped, that is every endpoint.
  See [mapping](mapping.md#beside-aspnet-core-endpoints-and-middleware).
- **Errors.** The application starts as it is mapped. So if it can't, the exception comes out of the `MapSystemWeb`
  line, before the server listens. See [starting and stopping](starting-and-stopping.md#where-its-exceptions-come-out).
- **HTTP versions.** Kestrel on .NET 10 speaks HTTP/1.1, HTTP/2 and HTTP/3. [Servers](servers.md#kestrel-on-net-10)
  sets up HTTPS.

The project above uses `Microsoft.NET.Sdk`, and names ASP.NET Core's shared framework itself. A project on
`Microsoft.NET.Sdk.Web`, as `dotnet new web` makes, is untested. It has the shared framework already, so it needs no
`FrameworkReference`. It also takes `.config` files as content of its own, so the `Content` item above stops its build
with `NETSDK1022`. There, remove the folder's items before adding them:

```xml
<ItemGroup>
    <Content Remove="site\**\*" />
    <Content Include="site\**\*" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

## A .NET Framework 4.8 host

The project file:

```xml
<Project Sdk="Microsoft.NET.Sdk">

    <PropertyGroup>
        <TargetFramework>net48</TargetFramework>
        <OutputType>Exe</OutputType>
        <PlatformTarget>x64</PlatformTarget>
    </PropertyGroup>

    <ItemGroup>
        <PackageReference Include="Alethic.AspNetCore.SystemWeb" Version="*-*" />
        <PackageReference Include="Microsoft.Extensions.Logging.Console" Version="8.0.1" />
    </ItemGroup>

    <!-- The classic ASP.NET application, copied beside the host. -->
    <ItemGroup>
        <Content Include="site\**\*" CopyToOutputDirectory="PreserveNewest" />
    </ItemGroup>

</Project>
```

`Program.cs`:

```csharp
// .NET Framework 4.8
using System;
using System.IO;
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
            .UseKestrel()
            .UseUrls("http://localhost:5000")
            .ConfigureLogging(logging => logging.AddConsole())
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app => app.MapSystemWeb("/", site))
            .Build()
            .Run();
    }
}
```

- **`PlatformTarget`** makes the host a 64-bit process. Without it, the .NET SDK builds a .NET Framework executable for
  x86, and the application would run in a 32-bit process.
- **`Microsoft.Extensions.Logging.Console`** gives the host a log. A plain `WebHostBuilder` has none, and the messages
  that explain a failure are in the log. Version 8 matches the `Microsoft.Extensions` packages that ASP.NET Core 2.3
  brings.
- **C# 7.3.** A .NET Framework project compiles C# 7.3 unless it sets `LangVersion`. Every .NET Framework example in
  this manual keeps to C# 7.3, so that it compiles in this project as shown.
- **HTTP versions.** Kestrel 2.3 speaks HTTP/1.x only. See [servers](servers.md#kestrel-23-on-net-framework).
- **Errors.** `Configure` runs as the host starts. So if the application can't start, the exception comes out of
  `Run()`, or `Start()`, not out of the `MapSystemWeb` line or `Build()`. ASP.NET Core writes
  `Application startup exception` to the console with it. See
  [starting and stopping](starting-and-stopping.md#where-its-exceptions-come-out).

## The application's folder

A one-page application has two files. `site\web.config`:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
    <system.web>
        <compilation targetFramework="4.8" />
        <httpRuntime targetFramework="4.8" />
    </system.web>
</configuration>
```

And `site\Default.aspx`, one line:

```aspx
<%@ Page Language="C#" %>Classic ASP.NET on .NET Framework <%= Environment.Version %>
```

Nothing in this `web.config` is the library's: an application keeps its own as it is. See
[web.config settings](web-config.md).

- **Copy it, or leave it where it is.** The `Content` item in the project files copies `site` beside the host. To serve
  an application from its own folder, leave the item out and map that folder instead, with the same call on both
  targets:

  ```csharp
  app.MapSystemWeb("/", @"C:\sites\legacy");
  ```
- **Pass an absolute path.** A relative one is resolved against the process's current directory, not the content
  root, and a Windows service's current directory is `C:\Windows\System32`. The hosts above pass
  `Path.Combine(AppContext.BaseDirectory, "site")`, the folder beside the host.
- **The library writes nothing to the folder.**
- **Modules and handlers register in `<system.web>`.** ASP.NET runs its classic pipeline here, as in IIS's classic
  mode, and nothing reads `<system.webServer>`. An application that registers its modules or handlers only there, for
  IIS's integrated pipeline, needs them in `<httpModules>` and `<httpHandlers>` too. See
  [Coming from IIS](differences-from-iis.md#classic-pipeline-only).

## What the build puts beside the host

Beside the host's own files:

```text
bin\Debug\net10.0\
    Alethic.AspNetCore.SystemWeb.dll
    site\
        Default.aspx
        web.config
    systemweb\
        Alethic.AspNetCore.SystemWeb.Shim.dll
        Alethic.AspNetCore.SystemWeb.Shim.pdb
```

A .NET Framework host has the same in `bin\Debug\net48\`, with ASP.NET Core 2.3's assemblies.

- **`systemweb\Alethic.AspNetCore.SystemWeb.Shim.dll`** is the library's .NET Framework side: the part that runs on
  .NET Framework, in each application's AppDomain. ASP.NET loads it from this folder, so the library puts nothing in
  the application's `bin`.
- **Its version must be the library's.** Both come from the package.
- **`dotnet publish` puts the folder beside the published host too.** Deploy it with the host; see
  [deployment](deployment.md#how-systemweb-gets-there).
- **If it is missing, or from another version,** the first mapping fails with an exception that says so. See
  [troubleshooting](troubleshooting.md#the-host-doesnt-start).

## Run it

```shell
dotnet run
```

Then browse to `http://localhost:5000/`, ASP.NET Core's default address. The page says:

```text
Classic ASP.NET on .NET Framework 4.0.30319.42000
```

`4.0.30319.42000` is what .NET Framework 4.8 gives as `Environment.Version`. The page runs on .NET Framework, whichever
target the host has.

The log has six messages from the library at Information, in this order:

| Category | Message |
| --- | --- |
| `Alethic.AspNetCore.SystemWeb.Shim` | `.NET Framework {version} ready in the default AppDomain, from {path}` |
| `Alethic.AspNetCore.SystemWeb.Applications` | `{VirtualPath} at {PhysicalPath} is ASP.NET application {AppId}.` |
| `Alethic.AspNetCore.SystemWeb.Shim` | `ASP.NET AppDomain {id} up for {vpath} (host {token})` |
| `Alethic.AspNetCore.SystemWeb.Shim` | `The .NET Framework thread pool starts {min} worker threads and {minIo} for I/O without delay, and has at most {max} and {maxIo}, as it stands once ASP.NET has come up for {vp} at {pp}.` |
| `Alethic.AspNetCore.SystemWeb.Applications` | `ASP.NET AppDomain for {VirtualPath} at {PhysicalPath} (host {Token}) created in {Elapsed} ms.` |
| `Alethic.AspNetCore.SystemWeb.Threads` | `The ASP.NET application for {VirtualPath} at {PhysicalPath} runs its requests on dedicated threads, {Count} at most at once in an AppDomain.` |

- **The first** comes once per process, as the .NET Framework side starts.
- **The second** gives the application's app ID, such as `SystemWeb/6a342f46`. It stays the same through every recycle
  and every restart of the host.
- **The third and fifth** say that the application's first AppDomain is up, and how long it took to create.
- **The fourth** comes once per process too: [threads](threads.md#the-net-framework-thread-pool) has what the limits
  mean.
- **The sixth** comes once per application. It says which threads run the application's requests, dedicated ones by
  default, and how many at most at once in an AppDomain: its [`MaxConcurrentThreads`](threads.md#maxconcurrentthreads).
  With [`ThreadPool`](threads.md#threadpool) it says what the application asks of the pool with `MinPoolThreads`.
- **All six come before the server listens**, as `StartImmediately`, on by default, creates the first AppDomain as the
  application is mapped.
- **Then the server says where it listens:** `Now listening on: http://localhost:5000`. On .NET 10 that line is in the
  log, under `Microsoft.Hosting.Lifetime`. On .NET Framework, ASP.NET Core 2.3 writes it to the console itself.

If the page doesn't come, [troubleshooting](troubleshooting.md) has the messages to look for, and what to do.

## Where next

- [Mapping an application](mapping.md): other paths, several applications, and their order.
- [Recycling](recycling.md): what a change to the application's files does.
- [Servers: Kestrel and HTTP.sys](servers.md): HTTPS, HTTP/2 and HTTP/3, and HTTP.sys.
- [Windows sign-in and client certificates](sign-in-and-certificates.md): signing Windows users in, on each server.
- [Deployment](deployment.md): what to ship, and how to update a running application.
- [Logging](logging.md): the log on each target, and its messages.
- [Coming from IIS](differences-from-iis.md): what differs from IIS, and what replaces each IIS feature.
