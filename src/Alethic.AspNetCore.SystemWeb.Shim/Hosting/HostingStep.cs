using System;

using Alethic.AspNetCore.SystemWeb.Interop;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// One step of an <see cref="ApplicationHosting"/>'s pipeline. It does its part, calls <paramref name="next"/> for the
/// steps after it, and then, by what came of those, finishes its part or takes it back, if it can. Returns what
/// <paramref name="next"/> returned; or, without calling it, one of the codes of <see cref="NativeBridgeTable.CreateHost"/>:
/// the last step the one for how the application came up, any other the one that says why there is nothing for the host to
/// call. Throws if it fails.
/// </summary>
delegate int HostingStep(HostingContext context, Func<int> next);
