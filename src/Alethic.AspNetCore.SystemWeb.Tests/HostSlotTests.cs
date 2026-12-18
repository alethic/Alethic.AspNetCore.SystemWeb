using System;
using System.Runtime.InteropServices;

using Alethic.AspNetCore.SystemWeb.Interop;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The host's count of the calls into an ASP.NET AppDomain, with a delegate standing in for the AppDomain's
/// <c>Release</c>.
/// </summary>
public sealed unsafe class HostSlotTests
{

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    delegate void ReleaseEntry();

    [Fact]
    public void ReleaseOnItsWayCountsAsARunningCall()
    {
        var slot = new HostSlot(0);
        var retired = -1;

        // ASP.NET's Stop arrives after the last call out has claimed the Release, and before that Release is made: here,
        // while it is being made, which is the same to Retire
        ReleaseEntry release = () => retired = slot.Retire(out _);
        slot.Table->Release = Marshal.GetFunctionPointerForDelegate(release);

        // a request the AppDomain refused, as it does once ASP.NET has begun to stop its NativeHost
        Assert.True(slot.TryEnter());
        slot.MarkRetired();
        slot.Exit();
        GC.KeepAlive(release);

        // 0 would let ASP.NET unload the AppDomain before the Release reaches it
        Assert.Equal(1, retired);
    }

}
