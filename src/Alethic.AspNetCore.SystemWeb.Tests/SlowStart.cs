using System.IO;
using System.Threading.Tasks;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Gives an application start-up code that runs until it may go on, for a minute at most.
/// </summary>
sealed class SlowStart
{

    const string Code = @"
public static class Start
{
    static string Data(string file) { return System.IO.Path.Combine(System.Web.HttpRuntime.AppDomainAppPath, ""App_Data"", file); }

    public static void AppInitialize()
    {
        System.IO.File.WriteAllText(Data(""starts""), """");
        for (int i = 0; i < 1200 && !System.IO.File.Exists(Data(""go"")); i++)
            System.Threading.Thread.Sleep(50);
    }
}";

    readonly string data;

    public SlowStart(string site)
    {
        data = Path.Combine(site, "App_Data");
        Directory.CreateDirectory(Path.Combine(site, "App_Code"));
        File.WriteAllText(Path.Combine(site, "App_Code", "Start.cs"), Code);
    }

    public bool HasBegun => File.Exists(Path.Combine(data, "starts"));

    /// <summary>
    /// Lets it go on, and returns once <paramref name="requests"/> have ended, however they did.
    /// </summary>
    public Task GoAsync(params Task[] requests)
    {
        File.WriteAllText(Path.Combine(data, "go"), "");
        return Task.WhenAll(requests).ContinueWith(_ => { }, TaskScheduler.Default);
    }

}
