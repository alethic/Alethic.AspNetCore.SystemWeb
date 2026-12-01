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
dotnet restore Huygens.slnx
dotnet msbuild -p:Configuration=Release Huygens.dist.msbuildproj
```

Packages land in `dist/nuget`, test suites in `dist/tests`. Run a suite by running its executable:
`src/Huygens.Tests/bin/Release/<tfm>/Huygens.Tests.exe`, for `net48` and `net10.0`. Everything needs Windows with
.NET Framework 4.8.

## Design rules

- **In-process only.** Kestrel and ASP.NET run in one process, on both targets. A front end proxying to a worker
  process was tried and rejected: the host service is the unit that gets recycled. Do not propose a process boundary.
- **One bridge for both targets.** Requests cross into the ASP.NET AppDomain through native function pointers, on
  .NET Framework as on .NET 10; only starting the .NET Framework runtime is .NET 10's own (`Interop/FrameworkRuntime.cs`).
  No remoting on the request path.
- **The two sides share `src/Huygens/Interop/NativeTables.cs`**, compiled into both assemblies. Change a table there
  and both sides change together; never declare one side's layout separately.
- **Nothing may throw across the native boundary**, in either direction: it ends the process. Every entry point and
  callback catches everything.
- **`Huygens.SystemWeb` depends on nothing but the framework.** It is embedded in `Huygens`, written into each
  application's `bin` folder and loaded by the ASP.NET AppDomain from there.
- **Never `Marshal.GetDelegateForFunctionPointer` on the bridge's pointers.** In a .NET Framework host both sides share
  one runtime, and .NET Framework hands back the original delegate, of the other side's type. Call through C#
  function pointers (`delegate* unmanaged[Stdcall]`), which compile for net48 too.
- Adding a package: `dotnet add package`, with `--framework net48` for the .NET Framework side of `Huygens`. When the
  newest version no longer supports net48, name the newest that does with `--version`.

[docs/architecture.md](docs/architecture.md) explains the design and records what was learned getting here.
