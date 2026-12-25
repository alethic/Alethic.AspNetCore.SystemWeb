# Deployment

A deployment is the host's published output, with the `systemweb` folder beside it, and each application's folder,
wherever the host's mappings point. The machine needs Windows with .NET Framework 4.8, and for a .NET 10 host the
ASP.NET Core 10 runtime. It needs no IIS.

## What the machine needs

- **Windows, with .NET Framework 4.8,** on both targets. System.Web runs nowhere else. The library's tests run on .NET
  Framework 4.8.1, the in-place update of 4.8; a machine with 4.8 alone is untested.
- **For a .NET 10 host, the ASP.NET Core 10 runtime,** as for any ASP.NET Core application that is published to depend
  on it. Publishing self-contained is untested.
- **No IIS.** The host serves requests itself, with Kestrel or HTTP.sys: see [servers](servers.md).
- **Full trust.** Partial trust isn't supported: see [web.config settings](web-config.md#trust).
- **On .NET 10, CET shadow stacks off.** The package sees to that in the host's project
  ([getting started](getting-started.md#install-the-package)). If something turns them back on, the first mapping
  fails: see [troubleshooting](troubleshooting.md#the-host-doesnt-start).
- **The host's bitness and account.** The application runs in the host's process, so with its bitness, and as its
  account, except where a request impersonates another. Only x64 hosts are tested. In a 32-bit host,
  `MaxConcurrentThreads` is 500 at most by default ([threads](threads.md#maxconcurrentthreads)), and on .NET 10 the
  mapping of an application with `ThreadPool` fails ([threads](threads.md#a-32-bit-host-on-net-10)).
- **Not covered:** Windows Server Core and Windows containers; whether the "ASP.NET 4.8" Windows feature must be on;
  32-bit and ARM64 hosts. [Getting started](getting-started.md#what-you-need) lists what else is untested.

## What a deployment holds

```shell
dotnet publish -c Release
```

Run in the folder of getting-started's .NET 10 host, with its project file named `Host.csproj`, it leaves:

```text
bin\Release\net10.0\publish\
    Alethic.AspNetCore.SystemWeb.dll
    Host.deps.json
    Host.dll
    Host.exe
    Host.pdb
    Host.runtimeconfig.json
    site\
        Default.aspx
        web.config
    systemweb\
        Alethic.AspNetCore.SystemWeb.Shim.dll
        Alethic.AspNetCore.SystemWeb.Shim.pdb
```

And for getting-started's .NET Framework 4.8 host:

```text
bin\Release\net48\publish\
    Alethic.AspNetCore.SystemWeb.dll
    Host.exe
    Host.exe.config
    Host.pdb
    Microsoft.AspNetCore.Connections.Abstractions.dll
    ...
    System.ValueTuple.dll
    site\
        Default.aspx
        web.config
    systemweb\
        Alethic.AspNetCore.SystemWeb.Shim.dll
        Alethic.AspNetCore.SystemWeb.Shim.pdb
```

Copy the publish folder, whole, to the machine, and run `Host.exe` there.

- **Three parts:** the host's output, the `systemweb` folder beside it, and each application's folder. Here the
  application is `site`, beside the host, where getting-started's `Content` item puts it. An application mapped at a
  folder of its own, such as `C:\sites\legacy`, is deployed to that folder instead.
- **On .NET Framework,** the output also has some 50 assemblies of ASP.NET Core 2.3, `Microsoft.Extensions` and
  `System`, and `Host.exe.config`, with the binding redirects they need. Deploy them all.
- **Why a `systemweb` folder:** each ASP.NET AppDomain loads the library's .NET Framework side,
  `Alethic.AspNetCore.SystemWeb.Shim.dll`, from that folder, by its path, never from the application's `bin`. So the
  application's folder needs nothing added, and the library writes nothing there.
- **Its version must be the library's.** Both come from the package, and the first mapping checks.
- **Several applications in one host** share its process: one .NET Framework runtime, one thread pool
  ([threads](threads.md#the-net-framework-thread-pool)), and one AppDomain created at a time, so that one application's
  slow start delays the next ([mapping](mapping.md#several-applications-and-their-order)). Those with `ThreadPool` run
  their requests on the host's thread pool, the same one on .NET Framework, and .NET 10's on .NET 10: the most
  `MinPoolThreads` that one of them asks for is the pool's minimum, for the pages that block in all of them
  ([threads](threads.md#the-thread-pools-minimum)).

## How `systemweb` gets there

- **Building and publishing put it beside the host,** and keep it in step with the library when the package changes,
  to an earlier version too.
- **A deployment made by hand,** a copy of the build's output, say, must copy the folder with the host.
- **A missing folder fails the first mapping,** with a `FileNotFoundException`:
  `Alethic.AspNetCore.SystemWeb.Shim.dll is not in a systemweb folder beside the application; looked in {folders}.
  Building or publishing an application that references the Alethic.AspNetCore.SystemWeb package puts it there; an
  application deployed by hand needs its systemweb folder too.`
- **A folder from another version** fails it with an `InvalidOperationException`: `{file} is version {actual}, but this
  Alethic.AspNetCore.SystemWeb.dll is version {expected}. Both come from the same package; redeploy the application's
  systemweb folder.`
- **On .NET 10,** either comes out of the `MapSystemWeb` line, and a host that doesn't catch it ends with
  `Unhandled exception.` and the exception.
- **On .NET Framework,** either comes out of `Run()`, and ASP.NET Core logs `Application startup exception` at
  Critical. See [starting and stopping](starting-and-stopping.md#where-its-exceptions-come-out).
- **Untested:** single-file, self-contained and trimmed publishing, and native AOT.

## The application's folder

- **Pass an absolute path.** A relative one is resolved against the process's current directory, not the content
  root, and a Windows service's current directory is `C:\Windows\System32`. For a folder beside the host, use
  `Path.Combine(AppContext.BaseDirectory, "site")`, as getting-started does.
- **The host's account needs to read it,** and to write wherever the application itself writes, such as its `App_Data`.
  Requests run as that account, unless the application impersonates the signed-in user, though not in a task that a page
  starts, or middleware another account, though only on the request's thread: see
  [sign-in](sign-in-and-certificates.md#anonymous-requests-impersonation-and-file-permissions).
- **The library writes nothing to it.** ASP.NET writes its compiled output elsewhere: see
  [below](#compiled-output-and-app-ids).
- **Precompiled applications**, made with `aspnet_compiler` and marked by `PrecompiledApp.config`, are untested.

## Compiled output and app IDs

```xml
<configuration>
    <system.web>
        <compilation targetFramework="4.8" tempDirectory="C:\sites\temp" />
        <httpRuntime targetFramework="4.8" />
    </system.web>
</configuration>
```

ASP.NET compiles an application's pages, `App_Code` and `Global.asax` into `Temporary ASP.NET Files`, as under IIS.
`compilation`'s `tempDirectory` puts that output in another folder, as in this `web.config`. ASP.NET creates the folder
if it isn't there, and the host's account must be able to write to it.

- **By default** the output is in the .NET Framework's own folder:
  `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\Temporary ASP.NET Files` for a 64-bit host. For an account that
  can't write there, as an ordinary user's can't, ASP.NET uses `Temporary ASP.NET Files` in the account's temporary
  folder, `%TEMP%`, instead. In a Windows service it doesn't: the application fails, with `The current identity
  ({account}) does not have write access to '{folder}'.` That is untested. Give a service's applications a
  `tempDirectory` its account can write to.
- **Each application has a folder of its own** there, named for its path, `root` for `/`, and in that, one for its app
  ID.
- **The same folder and path give the same app ID,** so ASP.NET reuses what it has compiled, across recycles and
  across restarts of the host. As the application starts, the host logs its app ID at Information:
  `{VirtualPath} at {PhysicalPath} is ASP.NET application {AppId}.` See
  [starting and stopping](starting-and-stopping.md#app-ids).
- **Another folder gives another app ID.** An application deployed to a new folder for each release is compiled anew,
  and the old output stays in `Temporary ASP.NET Files` until it is deleted.
- **A change to `tempDirectory`** recycles the application, as any change to its `web.config` does, unless its
  `Recycling` is `Never`.
- **Two processes** that serve the same folder at the same path at once would share an app ID, and so the compiled
  output. That is untested.

## Running as a Windows service

Running the host as a service is ASP.NET Core's to do: with `UseWindowsService`, from
`Microsoft.Extensions.Hosting.WindowsServices`, on .NET 10, or `RunAsService`, from
`Microsoft.AspNetCore.Hosting.WindowsServices` 2.3, on .NET Framework. Neither is tested with the library. When the
host runs as a service:

- **Paths.** Pass absolute paths: a service's current directory is `C:\Windows\System32`.
- **Stopping.** The host's own shutdown timeout comes first, and then the applications' `ShutdownTimeout`, so the two
  add up. Keep their sum within the time the service manager allows a service to stop. With `UseWindowsService`, the
  service reports that it has stopped once the applications have, and at the latest once the host's `ShutdownTimeout`
  has passed since it was told to stop. Its process may be ended then, so give the host's enough for both. See
  [starting and stopping](starting-and-stopping.md#stopping-the-host).
- **The service's account** needs to read the applications' folders, and to write their compiled output
  ([above](#compiled-output-and-app-ids)). To impersonate signed-in users, it needs the right "Impersonate a client
  after authentication", which services' accounts have. On HTTP.sys, a URL prefix other than `localhost` needs a URL
  reservation for the account, or an administrator: see [servers](servers.md#httpsys).
- **Restarting.** If the host's process ends, whatever supervises it must start it again: for a service, the service
  manager, once the service's recovery actions are set to restart it.

## Updating a running application

To update an application without downtime, host it with `Overlapped`: the old copy serves until the new one has
started and warmed up. How to update it depends on its `Recycling`:

| `Recycling` | To update it |
| --- | --- |
| `OnChange` | Copy the new files over the old. ASP.NET recycles the application, and requests wait while the new AppDomain starts. For a long copy, put an `App_Offline.htm` in the application's folder first, and take it away last. |
| `Overlapped` | Copy `bin` before the pages ([why](recycling.md#the-old-copy)). The old copy serves until a new one has started and warmed up, and a deployment that doesn't work never serves: put it right, rather than leave it in place. Leave `App_Offline.htm` out: it takes the application offline at once. |
| `Never` | Stop the host, replace the files, and start the host again. |

- **Updating the host, or the library:** stop the process, replace the host's output and its `systemweb` folder
  together, and start it again.
- **An update that recycles or restarts the application** loses what it held in memory, in-process session state
  included: under `Overlapped`, at the takeover. See [what ASP.NET watches](recycling.md#what-aspnet-watches) and
  [what a recycle loses](recycling.md#what-a-recycle-loses).
- **Checking an update:** the host has no API to ask whether an application is up, or which files it runs on. Request
  a page, or watch the log. Under `Overlapped`, alert on `could not take over`: the old copy goes on serving, and
  nothing else shows that the new files aren't in use. See [logging](logging.md#what-to-alert-on).
- **The details** of each mode are in [recycling](recycling.md), and what `App_Offline.htm` does in each in
  [recycling](recycling.md#app_offlinehtm-in-each-mode).
