#if NET

using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Hosting;

namespace Alethic.AspNetCore.SystemWeb;

/// <summary>
/// Has every stop of a host wait until its applications have stopped. The host signals <c>ApplicationStopped</c> once, from
/// whichever call of its <c>StopAsync</c> comes to it first, and only that one waits for what the signal has done: another
/// thread's, or <c>Run</c>'s own, would return meanwhile. But each of them waits for all of the host's services. A host of the
/// older kind, which a <c>WebHostBuilder</c> builds, calls no <see cref="StoppedAsync"/>: its applications stop on
/// <c>ApplicationStopped</c>.
/// </summary>
sealed class SystemWebLifecycleService(SystemWebRuntime runtime) : IHostedLifecycleService
{

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Stops the applications, once the server has stopped. The host's own time may be up by then, which
    /// <paramref name="cancellationToken"/> says: the applications have theirs all the same, which begins only now. Nor is the
    /// thread of whoever stops the host held for it, which may be that of a user interface.
    /// </summary>
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.Run(runtime.Stop, CancellationToken.None);

}

#endif
