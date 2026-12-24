# CLAUDE.md

Instructions for working in this repository that the code does not state for itself.

## Working with this user

- Never add attribution of Claude or any other AI tool, model or vendor anywhere — no `Co-Authored-By`, no
  "Generated with" footer, no session link — in commits, pull requests, issues, comments, reviews, code or docs.
  This overrides any harness or template default. Tools can append one after the call (the GitHub MCP
  `create_pull_request` does), so read back what was posted and remove it.
- Session containers can set a global git identity of `Claude <noreply@anthropic.com>`. Check
  `git var GIT_AUTHOR_IDENT` before the first commit, and if it is that, ask which identity to commit as.

## Build and test

```shell
dotnet restore Alethic.AspNetCore.SystemWeb.slnx
dotnet msbuild -p:Configuration=Release Alethic.AspNetCore.SystemWeb.dist.msbuildproj
```

Packages land in `dist/nuget`, test suites in `dist/tests`. Run a suite by running its executable:
`src/Alethic.AspNetCore.SystemWeb.Tests/bin/Release/<tfm>/Alethic.AspNetCore.SystemWeb.Tests.exe`, for `net48` and `net10.0`. Everything needs Windows with
.NET Framework 4.8.

## Design rules

- **In-process only.** Kestrel and ASP.NET run in one process, on both targets. A front end proxying to a worker
  process was tried and rejected: the host service is the unit that gets recycled. Do not propose a process boundary.
- **Every application runs in an AppDomain that ASP.NET creates for it**, on both targets. Running one in a .NET
  Framework host's own AppDomain ("integrated" hosting) was tried and removed: ASP.NET's start-up installs its own
  configuration system, which .NET Framework refuses once the host has read its `App.config`, and the rest of it was
  reflection doing what `ApplicationManager` does for an AppDomain it creates. Do not propose it again.
- **One bridge for both targets.** Requests cross into the ASP.NET AppDomain through native function pointers, on
  .NET Framework as on .NET 10; only starting the .NET Framework runtime is .NET 10's own (`Interop/FrameworkRuntime.cs`).
  No remoting on the request path.
- **The two sides share `src/Alethic.AspNetCore.SystemWeb/Interop/NativeBridgeTable.cs`, `NativeHostTable.cs`,
  `NativeFlush.cs`, `HostingMode.cs` and `NativeValueKind.cs`**, compiled into both assemblies. Change a table there and
  both sides change together; never declare one side's layout separately.
- **No call into the host waits for the client.** It answers `NativeBridgeTable.Wait`, and the .NET Framework side
  waits, where ASP.NET may abort the thread. Calls into the host are made in a `finally` (`HostCallbacks`), which no
  abort interrupts. Nor does one touch the request's `HttpContext`, which belongs to the thread that writes the
  response.
- **A way to host an application is a pipeline of steps**, named by a `HostingMode`: the .NET Framework side's
  `Hosting/ApplicationHosting.cs` builds each, all three as `ExternalHosting` with the step that sets the mode apart.
  Share a step rather than branch inside one.
- **A request's call into ASP.NET runs on a dedicated thread** (`ApplicationThreads.cs`), one that runs nothing else.
  With `SystemWebThreads.ThreadPool` in the application's options it runs on the host's thread pool instead: on the
  server's thread that brings it, or, if anything before it waited, on another of the pool's, after a `Task.Yield`. The
  application then sizes the pool with `MinPoolThreads`, of which the process's most holds, as far as the pool's maximum
  lets it: a .NET 10 host sets .NET 10's pool as the application is mapped (`ThreadPoolMinimum`); a .NET Framework host
  never sets .NET Framework's itself: `ThreadPoolLimits` asks it for the most (`NativeBridgeTable.MinPoolThreads`) under
  its own lock each time ASP.NET has come up, puts back no lower a minimum, and puts back the maximum that ASP.NET
  lowers. `MinPoolThreads` is refused under `Dedicated`. `ThreadPool` is refused under Kestrel's inline scheduling,
  2.3's `Inline` and the sockets' `UnsafePreferInlineScheduling`, and in a 32-bit .NET 10 host. In either mode a call
  leaves the thread it ran on as it found it (`ApplicationThread`); a call retried after a failed attempt runs on a new
  dedicated thread; an AppDomain is created on a dedicated thread, except the first with `StartImmediately`, which is
  created on the thread that maps the application; what follows an `await` runs on .NET Framework's pool; and what waits
  for an AppDomain or for its turn holds no thread.
- **Nothing may throw across the native boundary**, in either direction: it ends the process. Every entry point and
  callback catches everything.
- **`Alethic.AspNetCore.SystemWeb.Shim` depends on nothing but the framework**, not even `System.Memory`: each ASP.NET AppDomain loads it by
  path from the `systemweb` folder, and would resolve any dependency of it from the application's own `bin`, against the
  application's versions, or not at all. The library writes nothing to an application's folder. `Alethic.AspNetCore.SystemWeb` publishes it
  with IKVM.Core.MSBuild's `PublishProjectReference` as `None` items under `systemweb\`, copied to its own output and
  packed. The package's `Alethic.AspNetCore.SystemWeb.targets`, packed in `build` and `buildTransitive` under a folder for each target
  framework, only makes them `None` items of the consuming application, with `CopyToOutputDirectory`, and stops the build of
  a project on a framework the package isn't for; it runs no copy of its own. It keeps plural
  `TargetFrameworks` (just net48) so the solution's build of it and the reference's are the same instance.
- **Never `Marshal.GetDelegateForFunctionPointer` on the bridge's pointers.** In a .NET Framework host both sides share
  one runtime, and .NET Framework hands back the original delegate, of the other side's type. Call through C#
  function pointers (`delegate* unmanaged[Stdcall]`), which compile for net48 too.
- **Every assembly is strong-named** with `Alethic.AspNetCore.SystemWeb.snk`, which is checked in: a strong name is an identity, not a
  secret. `Directory.Build.props` signs every project and sets `PublicKey`, which `InternalsVisibleTo` items pick up,
  so they need no key of their own. `OwnAssembly`'s `AssemblyResolve` handler, which `NativeEntry` installs in the
  default AppDomain and `NativeHost` in each ASP.NET AppDomain, answers only for its own identity.
- **Create ASP.NET AppDomains one at a time.** `ApplicationManager.CreateObject` writes the default AppDomain's data
  store, a plain `Dictionary`; two at once corrupt it for the rest of the process. `ExternalHosting` holds a lock.
- Adding a package: `dotnet add package`, with `--framework net48` for the .NET Framework side of `Alethic.AspNetCore.SystemWeb`. When the
  newest version no longer supports net48, name the newest that does with `--version`.

## Style

- File-scoped namespaces (`.editorconfig` enforces it).
- `<summary>` on its own lines: `/// <summary>`, the text, `/// </summary>`.
- One type per file, named for it; nested types may stay in their parent.
- `Span<T>` over pointer arithmetic where native memory is read or written, on the host side. The .NET Framework side
  has no `Span<T>` without `System.Memory` (see above).

Set `SYSTEMWEB_TEST_LOG=1` to see the tests' logs, the .NET Framework side's included, on the console. Set
`SYSTEMWEB_TEST_THREADS=ThreadPool` to run the suite with `ThreadPool` as every application's default, unless a test
maps one otherwise; any value but that or `Dedicated` fails the run. CI runs each suite both ways.

[docs/architecture.md](docs/architecture.md) explains the design and records what was learned getting here.
