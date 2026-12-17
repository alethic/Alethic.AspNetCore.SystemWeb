using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

using Alethic.AspNetCore.SystemWeb.Interop;

using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// How a request's state takes what the .NET Framework side hands over, with a context that records an abort standing
/// in for Kestrel's.
/// </summary>
public sealed unsafe class RequestStateTests : IDisposable
{

    /// <summary>
    /// More than may wait to be written without ASP.NET waiting too.
    /// </summary>
    const int Large = 300 * 1024;

    readonly RequestState state;
    readonly CountedFeatures features = new CountedFeatures();
    readonly Lifetime lifetime = new Lifetime();
    readonly Connection connection = new Connection();
    readonly ManualResetEvent room = new ManualResetEvent(false);

    public RequestStateTests()
    {
        state = CreateState();
    }

    RequestState CreateState()
    {
        var context = features.CreateContext();
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Features.Set<IConnectionLifetimeFeature>(connection);
        return new RequestState(context);
    }

    public void Dispose()
    {
        state.Free();
        room.Dispose();
    }

    /// <summary>
    /// Hands over <paramref name="length"/> bytes, ready to wait for room if asked to.
    /// </summary>
    int Flush(int length, FileStream? file = null, bool wait = true, RequestState? to = null)
    {
        fixed (byte* b = new byte[length])
        {
            var flush = new NativeFlush() { StatusCode = 200, Body = b, BodyLength = length };
            if (wait)
                flush.Room = room.SafeWaitHandle.DangerousGetHandle();
            if (file != null)
            {
                flush.File = file.SafeFileHandle.DangerousGetHandle();
                flush.FileLength = file.Length;
            }

            return (to ?? state).OnFlush(&flush);
        }
    }

    ResponseChunk Take()
    {
        Assert.True(state.Chunks.Reader.TryRead(out var chunk));
        return chunk;
    }

    [Fact]
    public void CloseComesAfterTheFlushesBeforeIt()
    {
        Assert.Equal(NativeBridgeTable.GoOn, Flush(7));
        state.Close();

        // ASP.NET takes the client for gone at once; whoever writes gets the flush first, and decides what the close does
        Assert.False(state.IsClientConnected);
        Assert.False(lifetime.Aborted);
        var flushed = Take();
        Assert.Equal(7, flushed.BodyLength);
        Assert.False(flushed.Close);
        state.OnTaken(flushed);
        Assert.True(Take().Close);
    }

    [Fact]
    public void FailedResponseEndsTheRequest()
    {
        // what the .NET Framework side sends when it cannot hand the end of a response over
        var flush = new NativeFlush() { StatusCode = -1, End = 1 };
        state.OnFlush(&flush);

        // whoever writes decides what becomes of what has gone out, and is done after it
        var failed = Take();
        Assert.True(failed.Failed);
        Assert.True(failed.End);
        Assert.True(state.Chunks.Reader.Completion.IsCompleted);
    }

    [Fact]
    public void ContextIsLeftToTheThreadThatWrites()
    {
        var uses = features.Uses;
        Flush(10);
        Assert.True(state.IsClientConnected);
        state.Close();
        EndThatCannotBeQueuedStillEndsTheRequest();
        Assert.Equal(uses, features.Uses);
    }

    [Fact]
    public void EndThatCannotBeQueuedStillEndsTheRequest()
    {
        // a name without a value, which only another build of the .NET Framework side could send
        var headers = "\0\u0001X";
        fixed (char* h = headers)
        {
            var flush = new NativeFlush() { StatusCode = 200, Headers = h, HeadersLength = headers.Length, End = 1 };
            var p = (IntPtr)(&flush);
            Assert.Throws<InvalidOperationException>(() => { state.OnFlush((NativeFlush*)p); });
        }

        Assert.True(lifetime.Aborted);
        Assert.False(state.IsClientConnected);
        Assert.False(state.Chunks.Writer.TryWrite(new ResponseChunk()));
    }

    [Fact]
    public void AspNetWaitsWhileMuchIsQueued()
    {
        Assert.Equal(NativeBridgeTable.GoOn, Flush(1000));
        room.Set();
        Assert.Equal(NativeBridgeTable.Wait, Flush(Large));
        Assert.False(room.WaitOne(0));

        // the first part written, nearly all is still queued
        state.OnTaken(Take());
        Assert.False(room.WaitOne(0));

        // then half of what may be is left
        var large = Take();
        state.OnWritten(large, Large - 128 * 1024 - 1);
        Assert.False(room.WaitOne(0));
        state.OnWritten(large, 1);
        Assert.True(room.WaitOne(0));
        state.OnTaken(large);

        // and all of it is written, so the next finds room
        Assert.Equal(NativeBridgeTable.GoOn, Flush(1000));
    }

    [Fact]
    public void AspNetWaitsForWhatIsDroppedToo()
    {
        Assert.Equal(NativeBridgeTable.Wait, Flush(Large));
        state.OnTaken(Take());
        Assert.True(room.WaitOne(0));
    }

    [Fact]
    public void AspNetWaitsUntilItsFilesAreRead()
    {
        // a file may be changed or deleted once the flush that sends it returns, however short it is
        var path = Path.GetTempFileName();
        using (var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.DeleteOnClose))
        {
            file.Write(Encoding.ASCII.GetBytes("file"), 0, 4);
            file.Flush();
            Assert.Equal(NativeBridgeTable.Wait, Flush(10, file));
        }

        // the host has a handle of its own to it, which is good for as long as it needs
        var chunk = Take();
        Assert.Equal(14, chunk.Remaining);
        using (var read = new FileStream(chunk.File!, FileAccess.Read, 1))
        {
            read.Seek(0, SeekOrigin.Begin);
            Assert.Equal('f', read.ReadByte());
        }

        state.OnWritten(chunk, 14);
        Assert.False(room.WaitOne(0));
        state.OnTaken(chunk);
        Assert.True(room.WaitOne(0));
    }

    [Fact]
    public void EventIsClosedWithTheRequest()
    {
        // to which the host has a handle of its own meanwhile
        var other = CreateState();
        Assert.Equal(NativeBridgeTable.Wait, Flush(Large, to: other));
        Assert.Equal(2, KernelObject.CountHandles(room.SafeWaitHandle));
        other.Free();
        Assert.Equal(1, KernelObject.CountHandles(room.SafeWaitHandle));
    }

    [Fact]
    public void LastFlushNeverHasAspNetWait()
    {
        // it has nothing to wait with: the request ends, and what is queued goes out in its own time
        Assert.Equal(NativeBridgeTable.GoOn, Flush(Large, wait: false));
        Assert.Equal(NativeBridgeTable.GoOn, Flush(Large, wait: false));
    }

    [Fact]
    public void AspNetHearsThatTheClientHasGone()
    {
        Assert.Equal(NativeBridgeTable.GoOn, Flush(10));
        lifetime.Leave();
        Assert.Equal(NativeBridgeTable.ClientGone, Flush(Large));
        Assert.Equal(new[] { 10, Large }, Enumerable.Range(0, 2).Select(_ => Take().BodyLength).ToArray());
    }

    [Fact]
    public void ClientHasGoneOnceItsConnectionHas()
    {
        // Kestrel says no more of the request itself once the last of a response of known length is written
        Assert.True(state.IsClientConnected);
        connection.Close();
        Assert.False(lifetime.RequestAborted.IsCancellationRequested);
        Assert.False(state.IsClientConnected);
    }

    sealed class Connection : IConnectionLifetimeFeature
    {

        readonly CancellationTokenSource source = new CancellationTokenSource();

        public CancellationToken ConnectionClosed { get => source.Token; set => throw new NotSupportedException(); }

        public void Abort() => throw new NotSupportedException();

        public void Close() => source.Cancel();

    }

    sealed class Lifetime : IHttpRequestLifetimeFeature
    {

        readonly CancellationTokenSource source = new CancellationTokenSource();

        public CancellationToken RequestAborted { get => source.Token; set => throw new NotSupportedException(); }

        public bool Aborted { get; private set; }

        public void Abort() => Aborted = true;

        /// <summary>
        /// As the client goes.
        /// </summary>
        public void Leave() => source.Cancel();

    }

}
