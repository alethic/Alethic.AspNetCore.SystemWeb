using System;
using System.IO;
using System.Threading.Tasks;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// Requests for a page that holds its thread until it may go on. They say that they have begun to in a folder of their own: in
/// the site, hundreds of files at once are a flood of changes to ASP.NET, for which it recycles the application.
/// </summary>
sealed class WaitingPages : IDisposable
{

    readonly string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "systemweb-tests", Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>
    /// What to request, of an application at the root.
    /// </summary>
    public string Url => "/Thread.ashx?wait=" + Uri.EscapeDataString(folder);

    /// <summary>
    /// How many have run so far, whether they still wait or not.
    /// </summary>
    public int Count => Directory.GetFiles(folder, "waits-*").Length;

    /// <summary>
    /// Lets them go on, and waits for nothing: so that a thread of the test's own can, while the thread pool is held.
    /// </summary>
    public void Go() => File.WriteAllText(Path.Combine(folder, "go"), "");

    /// <summary>
    /// Lets them go on, as <see cref="Go"/> does, and returns once <paramref name="requests"/> have ended, however they did: a
    /// test asserts that afterwards, as it would hide what failed before.
    /// </summary>
    public Task GoAsync(params Task[] requests)
    {
        Go();
        return Task.WhenAll(requests).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    public void Dispose() => SiteHost.Delete(folder);

}
