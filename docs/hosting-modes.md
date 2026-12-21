# External and integrated hosting

An external application runs in an AppDomain that ASP.NET creates for it, as under IIS, and recycles when its files
change; it works on .NET 10 and on .NET Framework 4.8. An integrated application (.NET Framework only) runs in the
host's own AppDomain instead: it shares the host's assemblies and settings, never recycles, and lasts as long as the
process. Use external hosting, unless the application's code is to be compiled into its host, or its pages need what
the host's middleware puts in an `AsyncLocal`: [Choosing](#choosing) compares the two.

## The two modes

An AppDomain is how ASP.NET keeps an application apart from the rest of a process, and what it replaces when the
application recycles. External hosting lets ASP.NET create one for each application, as IIS does. Integrated hosting
runs the application in the host's own AppDomain, so the two share assemblies, settings and lifetime.

| | External | Integrated (.NET Framework only) |
| --- | --- | --- |
| Mapped with | `MapSystemWeb`, or `AddSystemWebApplication` and `MapSystemWebApplication` | `MapIntegratedSystemWeb`, or `AddIntegratedSystemWebApplication` and `MapSystemWebApplication` |
| Host | .NET 10 or .NET Framework 4.8 | .NET Framework 4.8 |
| AppDomain | one that ASP.NET creates for the application | the host's own |
| A change to `web.config` or `bin` | recycles the application, as its `Recycling` option says | nothing; the next process has it |
| Assemblies | the application's `bin` | the host's folder |
| Applications in a process | any number | one, with no other beside it |

"Integrated" names where the application runs, not IIS's integrated pipeline: the application runs in ASP.NET's classic
pipeline in both modes ([What an application sees](the-request.md#the-classic-pipeline)). The registered forms, which
serve one application at several paths, are in [One application at several paths](registered-applications.md).

## External

[Getting started](getting-started.md) maps an external application on each target. What follows holds for every one:

- **Any number in a process.** Each application has its own path and its own AppDomain, and in it its own `bin`,
  configuration, session state and static fields.
  [Mapping an application](mapping.md#several-applications-and-their-order) says how to map several.
- **It recycles** when its files change, as its `Recycling` option says. See [Recycling](recycling.md).
- **It is the only mode on .NET 10.**
- **A process creates one AppDomain at a time**, for all its applications: a second waits until the first has been
  created, whichever applications they are for. So one application's slow start-up code, in a
  `PreApplicationStartMethod` or `AppInitialize`, delays every other application whose AppDomain is to be created
  meanwhile: at the host's start ([`StartImmediately`](starting-and-stopping.md#startimmediately)), at a first request,
  or at a recycle ([`Overlapped`](recycling.md#overlapped)).
- **Not covered:** how many applications one process can hold, and what each costs in memory and start-up time. They
  have not been measured. Each AppDomain loads its own copy of what its application uses, and threads that wait in pages
  count against the process's memory too ([Threads and concurrency](threads.md#memory)).

## Integrated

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
            .Configure(app => app.MapIntegratedSystemWeb("/", site))
            .Build()
            .Run();
    }
}
```

This is the host of [A .NET Framework 4.8 host](getting-started.md#a-net-framework-48-host), with
`MapIntegratedSystemWeb` in place of `MapSystemWeb`, and it builds with that section's project file. `AddSystemWeb` is
needed in both modes. The application's folder is `site`, beside the executable. It can't be the executable's own
folder, or a folder that has the executable's folder in it, unless that is below `bin` or another of the
`HiddenSegments` ([below](#what-integrated-hosting-refuses)).

- **It lasts as long as the process.** Its assemblies load from the host's folder, not the application's `bin`, and
  without shadow copies, so they stay locked while the process runs.
- **It never recycles,** and its `Recycling` option is ignored. ASP.NET watches none of its files: a change to
  `web.config`, `bin` or `Global.asax` does nothing while the process runs, and static files are served as they are.
  [`Never`](recycling.md#never) says what that means for its pages and caches. To deploy, stop the process, replace the
  files, and start it again ([Deployment](deployment.md#updating-a-running-application)).
- **A page runs in the context of the host's request.** What the host's middleware has put in an `AsyncLocal`, such as
  `Activity.Current`, or in the logical call context, reaches the page.
- **When the host stops,** the application ends as it would in an AppDomain that unloads: its requests finish,
  registered objects stop, `Application_End` runs, and then its own `AppDomain.DomainUnload` handlers.
- **If the application ends itself, the host stops**, as nothing can start it again in that process. That happens when:
  - it calls `HttpRuntime.UnloadAppDomain()`;
  - ASP.NET finds at its first request that it can't initialize it, with `StartImmediately` off;
  - its `web.config` sets an `idleTimeout`, and the application has been idle that long (untested).

  The host logs a Critical entry:

  `The ASP.NET application for {VirtualPath} at {PhysicalPath} is ending, and can't start again in this process, so the
  host is stopping. The log has ASP.NET's reason.`

  Then the host stops as if it had been asked to, `Run()` returns, and the process exits with the code `Main` returns:
  0, unless `Main` says otherwise. Whatever runs the process must start it again after any exit, a clean one included.
  [Running as a Windows service](deployment.md#running-as-a-windows-service) says what that means for a service.
- **A process with an `AppDomainManager` of its own** keeps it, so ASP.NET's isn't used. Then what a request sets
  `Thread.CurrentPrincipal` to may not last over an `await`. The .NET Framework side logs a Warning for an application
  that would have had ASP.NET's: one with `aspnet:UseTaskFriendlySynchronizationContext` set to `true` in its
  `appSettings`, or, without that setting, an `httpRuntime` `targetFramework` of 4.5 or later.

  `The process has an AppDomainManager, {type}, so ASP.NET's isn't used: what a request sets Thread.CurrentPrincipal to
  may not last over an await.`

## What integrated hosting refuses

Integrated hosting refuses two kinds of thing, which fail in different ways: one throws from the mapping, and the other
fails ASP.NET's initialization of the application, with the reason only in the log.

**At the mapping.** An application's folder that has the host's own folder in it throws an `ArgumentException`, unless
the host's folder is below one of the `HiddenSegments`, such as `bin`:

`The application's folder {PhysicalPath} has the host's own folder {host} in it, whose assemblies and settings would be
served. Give the application a folder of its own, such as Path.Combine(AppContext.BaseDirectory, "site").`

**As ASP.NET initializes it.** Some settings need an AppDomain that ASP.NET creates for the application, and
`httpRuntime`'s `targetFramework` must be a version. With one of these in its `web.config`, ASP.NET can't initialize an
integrated application, as if the file didn't parse:

| The application's `web.config` has | The reason, in the log |
| --- | --- |
| partial trust, `<trust level="Medium" />` say | `The application asks for {level} trust, and the host runs in full trust. Map it with MapSystemWeb, which gives it an AppDomain of its own.` |
| a cache provider of its own, in `<cache defaultProvider="…">` | `The application asks for the cache provider {provider}, which ASP.NET takes only for an AppDomain it creates. Map it with MapSystemWeb, which gives it one.` |
| the legacy CAS model, `<trust level="Full" legacyCasModel="true" />` | `The application asks for the legacy CAS model, which the host doesn't have. Map it with MapSystemWeb, which gives it an AppDomain of its own.` |
| a `targetFramework` on `httpRuntime` that isn't a version | `The targetFramework of httpRuntime, '{value}', is not a version.` |

Partial trust is not supported in either mode, whatever the first row's message says: an external application in partial
trust can't load the library, so creating its AppDomain fails
([A broken application after start](starting-and-stopping.md#a-broken-application-after-start)). Whether `MapSystemWeb`
can run an application with the legacy CAS model is untested.

Where the failure shows depends on `StartImmediately`:

- **On**, the default: the mapping throws an `InvalidOperationException`,

  `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}. The log has the details.`

  and the .NET Framework side's Error in the log has the reason, as its exception:

  `ASP.NET could not initialize the application in AppDomain {id} (host {token}).`
- **Off:** the first request gets ASP.NET's error page, with 500, and the host logs a Warning:

  `ASP.NET could not initialize the application for {VirtualPath} at {PhysicalPath}, and answers its requests with the
  error until it ends the application, which stops the host.`

  Then the host stops, as [above](#integrated).

Other ways an integrated application fails to start:

| What | What the host sees |
| --- | --- |
| start-up code that unloads the AppDomain, such as an `AppInitialize` that calls `HttpRuntime.UnloadAppDomain()` | with `StartImmediately`, the mapping throws `InvalidOperationException`: `The ASP.NET application for {VirtualPath} at {PhysicalPath} ended as it started. Does its start-up unload its AppDomain?`; without it, the first request gets 503 and the host stops |
| an assembly that only the application's `bin` has | as for the settings above; the log's error names the assembly ([One project](#one-project-an-application-that-is-its-own-host)) |
| System.Web used by the host before the mapping | with `StartImmediately`, the mapping throws ([One project](#one-project-an-application-that-is-its-own-host)); without it, the first request gets 500 and the host stops |

[Troubleshooting](troubleshooting.md#the-host-doesnt-start) has these by their messages.

## One mode per process

A .NET Framework process runs any number of external applications, or one integrated application with no other beside
it. A mapping that would break the rule throws `InvalidOperationException`:

| The mapping | Message |
| --- | --- |
| a second integrated application | `A process starts one integrated application, once, and this one already has: start it again in a new process.` |
| an external application after an integrated one | `The process has started an integrated application, so it can't run another: give each its own process, or map them all with MapSystemWeb.` |
| an integrated application after an external one | `An integrated application must be the only classic ASP.NET application of its process, which has already started another: give each its own process, or map them all with MapSystemWeb.` |

The rule holds for the life of the process: an application that has stopped still counts.

## One project: an application that is its own host

An integrated application can be its own host, in one SDK-style project: the code of its pages is compiled into the
executable with `Program.cs`, its libraries are the project's references, and `site` holds only content, such as pages,
controls, static files and `web.config`.

```xml
<Project Sdk="Microsoft.NET.Sdk">

    <PropertyGroup>
        <TargetFramework>net48</TargetFramework>
        <OutputType>Exe</OutputType>
        <PlatformTarget>x64</PlatformTarget>
    </PropertyGroup>

    <ItemGroup>
        <Reference Include="System.Web" />
        <PackageReference Include="Alethic.AspNetCore.SystemWeb" Version="*-*" />
        <PackageReference Include="Microsoft.Extensions.Logging.Console" Version="8.0.1" />
    </ItemGroup>

    <!-- The pages, copied beside the host; their code is compiled into it. -->
    <ItemGroup>
        <Content Include="site\**\*" Exclude="site\**\*.cs" CopyToOutputDirectory="PreserveNewest" />
        <Compile Update="site\**\*.aspx.cs" DependentUpon="%(Filename)" />
    </ItemGroup>

</Project>
```

Its `Program.cs` is the one in [Integrated](#integrated). In the project file:

- **The `Content` item** copies the pages beside the executable, without their code.
- **The SDK compiles the code** into the executable, as it does every `.cs` file of the project.
- **The `Compile` item** only shows each code file under its page in Visual Studio.

A page names its class with `Inherits`, as `site\Default.aspx` does here, and `site\Default.aspx.cs` has the class:

```aspx
<%@ Page Language="C#" CodeBehind="Default.aspx.cs" Inherits="Legacy.DefaultPage" %>
<!DOCTYPE html>
<html>
<head runat="server"><title>One project</title></head>
<body>
    <form runat="server">
        <p><asp:Label ID="Greeting" runat="server" /></p>
        <p><asp:Button ID="Again" runat="server" Text="Again" OnClick="Again_Click" /></p>
    </form>
</body>
</html>
```

```csharp
// .NET Framework 4.8
using System;
using System.Web.UI;
using System.Web.UI.WebControls;

namespace Legacy
{
    public class DefaultPage : Page
    {
        protected Label Greeting;

        protected void Again_Click(object sender, EventArgs e)
        {
            ViewState["Clicks"] = Clicks + 1;
        }

        protected override void OnPreRender(EventArgs e)
        {
            Greeting.Text = "Compiled into " + GetType().BaseType.Assembly.GetName().Name
                + ", clicked " + Clicks + " times.";
            base.OnPreRender(e);
        }

        int Clicks
        {
            get { return ViewState["Clicks"] == null ? 0 : (int)ViewState["Clicks"]; }
        }
    }
}
```

The code files are compiled with the project, so they are C# 7.3 too, unless the project sets `LangVersion`. ASP.NET
compiles each page against the executable and every assembly beside it. It finds there the classes that `Inherits` and
`web.config` name without an assembly, and runs those assemblies' `PreApplicationStartMethod`s. What differs from an
application with a `bin` of its own:

- **The host's folder has the only assemblies.** ASP.NET still reads the names of those in the application's `bin`, but
  loads each from the host's folder. Where both have one, the host's is used. One that only the `bin` has fails the
  application as it starts, with the assembly's name in the log.
- **Binding redirects are the host's,** in its `.exe.config`, where the build writes them. Those in `web.config` do
  nothing.
- **`AppDomain.BaseDirectory` is the host's folder.** `HttpRuntime.BinDirectory` is still the application's `bin`.
- **An assembly in the host's folder that doesn't load** is left out, and the .NET Framework side logs a Warning, with
  the reason as its exception: `{file}, in the host's folder, does not load, so the application's pages can't use it.`
- **`ConfigurationManager` reads the application's `web.config`** once the application is mapped, for the host too.
  Settings that .NET Framework read for the host before that, `system.net`'s say, stay as the host's own file has them
  (untested).
- **Map the application before the host uses anything in System.Web,** such as `HttpRuntime`. Otherwise the
  application can't start. With `StartImmediately`, the mapping throws an `InvalidOperationException`:

  `Starting the ASP.NET application for {VirtualPath} at {PhysicalPath} failed: 0x{hr}. The log has the details.`

  The .NET Framework side's Error, `Starting the ASP.NET application for {vp} at {pp} in the host's AppDomain
  failed.`, has the reason, as its exception:

  `System.Web was used in the host before the application was mapped, and has started without it. Map the application
  before the host uses anything in System.Web.`

  Without `StartImmediately`, the first request gets 500, with the same Error in the log, and the host stops.
- **Pages are compiled again** at the next start of the process when an assembly of the host has changed. Nothing is
  compiled again while it runs.

There is no such project on .NET 10: the application's code runs on .NET Framework, so it can't be compiled into a .NET
10 host.

## Choosing

| If | Use |
| --- | --- |
| the host is .NET 10 | external |
| the process serves several applications | external |
| the application must recycle when its files change | external |
| the application has a cache provider of its own | external |
| the application needs partial trust | neither: partial trust is not supported |
| one application, whose code you want compiled into the host, deployed by replacing the whole process | integrated |
| one application whose pages must see what the host's middleware puts in an `AsyncLocal`, such as `Activity.Current` | integrated |

How the two compare in memory and start-up time is not measured.
[Starting, failing and stopping](starting-and-stopping.md) says when each starts and how it stops, and
[Deployment](deployment.md#updating-a-running-application) how to update each.
