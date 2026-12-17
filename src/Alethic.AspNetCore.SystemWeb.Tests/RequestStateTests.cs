using System;
using System.Buffers;
using System.Text;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// How a request's state takes what the .NET Framework side hands over, with a context that records an abort standing
/// in for Kestrel's.
/// </summary>
public sealed unsafe class RequestStateTests
{

    [Fact]
    public void CloseComesAfterTheFlushesBeforeIt()
    {
        var (state, lifetime) = Create();
        var body = Encoding.ASCII.GetBytes("flushed");
        fixed (byte* b = body)
            state.OnFlush(200, null, 0, null, 0, b, body.Length, false);

        state.Close();

        // ASP.NET takes the client for gone at once; the pump gets the flush first, and decides what the close does
        Assert.False(state.IsClientConnected);
        Assert.False(lifetime.Aborted);
        Assert.True(state.Chunks.Reader.TryRead(out var flushed));
        Assert.Equal(body.Length, flushed.BodyLength);
        Assert.False(flushed.Close);
        ArrayPool<byte>.Shared.Return(flushed.Body!);
        Assert.True(state.Chunks.Reader.TryRead(out var close));
        Assert.True(close.Close);
        state.Free();
    }

    [Fact]
    public void FailedResponseEndsTheRequest()
    {
        var (state, lifetime) = Create();

        // what the .NET Framework side sends when it cannot hand the end of a response over
        state.OnFlush(-1, null, 0, null, 0, null, 0, true);

        // what has gone out is incomplete, and the pump ends
        Assert.True(lifetime.Aborted);
        Assert.False(state.IsClientConnected);
        Assert.True(state.Chunks.Reader.Completion.IsCompleted);
        state.Free();
    }

    [Fact]
    public void EndThatCannotBeQueuedStillEndsTheRequest()
    {
        var (state, lifetime) = Create();

        // a name without a value, which only another build of the .NET Framework side could send
        var headers = "\0\u0001X";
        fixed (char* h = headers)
        {
            var p = (IntPtr)h;
            Assert.Throws<InvalidOperationException>(() => state.OnFlush(200, null, 0, (char*)p, headers.Length, null, 0, true));
        }

        Assert.True(lifetime.Aborted);
        Assert.True(state.Chunks.Reader.Completion.IsCompleted);
        state.Free();
    }

    static (RequestState State, Lifetime Lifetime) Create()
    {
        var context = new DefaultHttpContext();
        var lifetime = new Lifetime();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        return (new RequestState(context), lifetime);
    }

    sealed class Lifetime : IHttpRequestLifetimeFeature
    {

        public CancellationToken RequestAborted { get; set; }

        public bool Aborted { get; private set; }

        public void Abort() => Aborted = true;

    }

}
