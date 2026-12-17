using System;
using System.Linq;
using System.Threading.Tasks;

using Xunit.MicrosoftTestingPlatform;
using Xunit.Runner.InProc.SystemConsole;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The suite's entry point. On .NET Framework, started with <c>--serve-integrated</c>, it serves one integrated
/// application instead, for a test that needs a process for it; otherwise it runs the tests as the entry point xunit.v3
/// writes does, which this stands in for.
/// </summary>
public static class Program
{

    public static Task<int> Main(string[] args)
    {
#if !NET
        if (args.Length > 0 && args[0] == IntegratedSite.Command)
            return IntegratedSite.ServeAsync(args.Skip(1).ToArray());
#endif

        if (args.Any(arg => arg == "--server" || arg == "--internal-msbuild-node"))
            return TestPlatformTestFramework.RunAsync(args, SelfRegisteredExtensions.AddSelfRegisteredExtensions);

        return ConsoleRunner.Run(args);
    }

}
