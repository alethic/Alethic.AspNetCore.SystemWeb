using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;

using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

#if NET
using System.Net.Sockets;
#else
using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Emit;

using Microsoft.AspNetCore.Server.Kestrel.Core.Internal.Http;
#endif

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// One request in flight. The .NET Framework side knows it by its <see cref="Id"/>, a GC handle. Parts of the response, and a
/// close, arrive on whichever thread ASP.NET runs the request on, and queue for a <see cref="ResponseWriter"/> to write to
/// the server asynchronously. Nothing here waits for that: with much in the queue, ASP.NET is told to wait, on its side.
/// Nor does anything touch the <see cref="HttpContext"/>, which is for one thread at a time: the writer's.
/// </summary>
sealed class RequestState
{

    /// <summary>
    /// How many bytes may wait to be written before ASP.NET should wait too, which it does until half of them are left.
    /// </summary>
    const int Full = 256 * 1024;

#if !NET
    /// <summary>
    /// The full name of the type of the connections of Kestrel 2.3's sockets transport, which is internal to it.
    /// </summary>
    public const string SocketConnection = "Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets.Internal.SocketConnection";

    // Kestrel 2.3's own, set once the connection's input or output has completed, before its HTTP layer drops what is
    // written, or once the request is aborted; either way before its tokens are cancelled: see ServerTakesNoMore
    static readonly Func<object, int>? ioCompleted = CompileRead<int>(typeof(HttpProtocol), "_ioCompleted");

    // its sockets transport's own, per type of connection, set as it shuts one: before it completes the pipe the response goes
    // to, which lets a write that waits for room go on, and drops those after it
    static readonly ConcurrentDictionary<Type, Func<object, bool>?> shutDowns = new ConcurrentDictionary<Type, Func<object, bool>?>();
#endif

    readonly GCHandle handle;
    readonly IHttpRequestLifetimeFeature lifetime;
    readonly CancellationToken aborted;
    readonly CancellationToken disconnected;
    volatile bool closed;
    volatile bool failed;
    volatile bool whole;
    volatile bool toldGone;

#if NET
    // the connection's, if the server's transport has sockets: see ServerTakesNoMore
    readonly Socket? socket;
#else
    // Kestrel 2.3's HTTP layer, if that serves the request, which is the collection of the request's features itself; and the
    // connection as the server's transport has it. Middleware leaves both in place where it puts a lifetime of its own
    readonly HttpProtocol? protocol;
    readonly object? transport;

    // what says that the transport has shut the connection, if anything does
    readonly Func<object, bool>? shutDown;
#endif

    // guards the fields below it
    readonly object queueLock = new object();
    long queuedBytes;
    int queuedFiles;
    bool roomAwaited;
    EventWaitHandle? room;

    // of the flush that comes in: whether more parts of it follow the last that came, and whether it has failed
    bool partway;
    bool flushFailed;

    /// <param name="context">The request's context.</param>
    /// <param name="log">Where to log what becomes of the request.</param>
    /// <param name="body">The request's body, if it has one.</param>
    public RequestState(HttpContext context, RequestLog log, RequestBody? body = null)
    {
        Context = context;
        Log = log;
        Path = PathOf(context);
        RequestId = context.TraceIdentifier;
        Body = body;
        aborted = context.RequestAborted;
        lifetime = context.Features.Get<IHttpRequestLifetimeFeature>()!; // which asking for that puts there, if need be
        disconnected = context.Features.Get<IConnectionLifetimeFeature>()?.ConnectionClosed ?? CancellationToken.None;
#if NET
        socket = context.Features.Get<IConnectionSocketFeature>()?.Socket;
#else
        protocol = context.Features as HttpProtocol ?? lifetime as HttpProtocol;
        transport = context.Features.Get<IConnectionTransportFeature>();
        shutDown = transport != null ? GetShutDown(transport.GetType()) : null;
#endif
        handle = GCHandle.Alloc(this);
    }

    public static RequestState FromId(long id) => (RequestState)GCHandle.FromIntPtr(new IntPtr(id)).Target!;

    /// <summary>
    /// All of a request's path, as the log names it: with the path of the branch that maps the application, which tells
    /// the applications of a host apart.
    /// </summary>
    public static string PathOf(HttpContext context) => context.Request.PathBase.Add(context.Request.Path).Value is { Length: > 0 } path ? path : "/";

    /// <summary>
    /// The request's context, for the thread that writes the response.
    /// </summary>
    public HttpContext Context { get; }

    /// <summary>
    /// Where to log what becomes of the request, from any thread.
    /// </summary>
    public RequestLog Log { get; }

    /// <summary>
    /// The request's path, as <see cref="PathOf"/> gives it, for any thread.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// The request's ID, its <see cref="HttpContext.TraceIdentifier"/>, for any thread: ASP.NET Core's lines about the
    /// request carry it as <c>RequestId</c>.
    /// </summary>
    public string RequestId { get; }

    /// <summary>
    /// The request's body, or <c>null</c> for none.
    /// </summary>
    public RequestBody? Body { get; }

    /// <summary>
    /// The error ASP.NET answered the request with, as the application left it, as text: see <see cref="NativeFlush.Error"/>.
    /// <c>null</c> for none, and until the request has ended, which ends <see cref="Chunks"/> after this is set.
    /// </summary>
    public string? Error { get; private set; }

    /// <summary>
    /// With <see cref="Error"/>: the status the error stands for, below 500 for one that says the request was at fault.
    /// </summary>
    public int ErrorStatus { get; private set; }

    public long Id => (long)GCHandle.ToIntPtr(handle);

    /// <summary>
    /// What is still to be written, in order. Whoever takes a part from it calls <see cref="OnTaken"/> when done with it.
    /// </summary>
    public Channel<ResponseChunk> Chunks { get; } = Channel.CreateUnbounded<ResponseChunk>(new UnboundedChannelOptions() { SingleReader = true });

    /// <summary>
    /// Cancelled once the client has gone, or once the host has given the request up: middleware that limits the time a request
    /// may take puts a token of its own there. Either way ASP.NET takes the client for gone, and nothing more is written.
    /// </summary>
    public CancellationToken Aborted => aborted;

    /// <summary>
    /// False once <see cref="Aborted"/> is cancelled, and as soon as ASP.NET has closed the connection or its response has
    /// failed, or the server takes no more of it, whatever there still is to write: <see cref="ServerTakesNoMore"/> may say so
    /// before the tokens do. Once a response is as long as its <c>Content-Length</c> says, Kestrel cancels nothing any more,
    /// though ASP.NET may be at work for the client still: so the connection counts as well.
    /// </summary>
    public bool IsClientConnected =>
        !closed && !failed && !aborted.IsCancellationRequested && !disconnected.IsCancellationRequested && !ServerTakesNoMore;

    /// <summary>
    /// Whether the client has gone, or the host has given the request up, as far as the server says: what
    /// <see cref="IsClientConnected"/> also takes for that, but not ASP.NET's own close, nor a failure of the response.
    /// </summary>
    public bool IsClientGone => aborted.IsCancellationRequested || IsConnectionGone;

    /// <summary>
    /// Whether the connection has gone, as far as the server says. Nobody is left to answer then, as there may be where only the
    /// host has given the request up.
    /// </summary>
    public bool IsConnectionGone => disconnected.IsCancellationRequested || ServerTakesNoMore;

    /// <summary>
    /// Whether ASP.NET has been told the client has gone, but for its own close: <see cref="IsClientGone"/>, or writing the
    /// response has failed, as when the client leaves before the server's tokens say so.
    /// </summary>
    public bool HasLostClient => IsClientGone || failed;

    /// <summary>
    /// Whether a flush fails whose client was there as it began: ASP.NET has closed the connection since, or writing the
    /// response has failed, or <see cref="IsClientGone"/> before the client could have the whole response. Whether it could is
    /// asked last, as <see cref="OnLastWrite"/> comes before the client has the last of it, and so before it leaves with it.
    /// </summary>
    bool IsCutShort => closed || failed || IsClientGone && !whole;

#if NET
    /// <summary>
    /// Whether the server takes no more of the response, though its tokens may not say so yet. Kestrel takes without a word what
    /// is written once the client has gone, and cancels its tokens only later, on the thread pool, in turn with all else that
    /// waits there. Its sockets transport disposes of the socket before it lets a write that waits for room go on, or drops one:
    /// so the socket says so at once, to whichever thread asks. That is of the whole connection: over HTTP/2 a client may give up
    /// one request and keep it, of which a flush of Kestrel's writer tells the <see cref="ResponseWriter"/>. Over another
    /// transport only that and the tokens tell; with another server, only the tokens. Throws nothing.
    /// </summary>
    public bool ServerTakesNoMore => socket is { Connected: false };
#else
    /// <summary>
    /// Whether the server takes no more of the response, though its tokens may not say so yet. Kestrel 2.3 takes without a word
    /// what is written once the client has gone, and cancels its tokens only later, on the thread pool, in turn with all else
    /// that waits there. Its sockets transport marks the connection shut before it lets a write that waits for room go on, or
    /// drops one, and its HTTP layer marks it before it drops what is written of its own accord, as once the client has closed
    /// its side: either says so at once, to whichever thread asks. Over another transport only the HTTP layer's mark and the
    /// tokens tell; with another server, or a version of Kestrel without those fields, only the tokens. Throws nothing.
    /// </summary>
    public bool ServerTakesNoMore =>
        shutDown?.Invoke(transport!) is true || protocol != null && ioCompleted?.Invoke(protocol) is 1;

    /// <summary>
    /// Whether Kestrel 2.3 serves the request, but <see cref="ServerTakesNoMore"/> cannot read all that it says at once: over
    /// another transport than its sockets, or in a version of it without the fields that say so.
    /// </summary>
    public bool MissesServerState => protocol != null && (ioCompleted == null || shutDown == null);

    /// <summary>
    /// What says that Kestrel 2.3's sockets transport has shut a connection of type <paramref name="type"/>, or <c>null</c> for
    /// another type, or a version of the transport without the field. Kept per type.
    /// </summary>
    static Func<object, bool>? GetShutDown(Type type) =>
        shutDowns.GetOrAdd(type, t => t.FullName == SocketConnection ? CompileRead<bool>(t, "_aborted") : null);

    /// <summary>
    /// A read of the private field <paramref name="name"/> that <paramref name="type"/> declares, from an instance of that type,
    /// if the field is there and a <typeparamref name="T"/>; otherwise <c>null</c>. Compiled, rather than read by reflection,
    /// which boxes what it reads: it is read after every piece of a response, and whenever ASP.NET asks whether the client is
    /// connected, which a page may do for every row. Volatile, as another thread sets it. Throws nothing, nor does what it
    /// returns, given an instance of the type.
    /// </summary>
    static Func<object, T>? CompileRead<T>(Type type, string name)
    {
        try
        {
            const BindingFlags Own = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            if (type.GetField(name, Own) is not { } field || field.FieldType != typeof(T))
                return null;

            var read = new DynamicMethod(name, typeof(T), [typeof(object)], type, skipVisibility: true);
            var il = read.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, type);
            il.Emit(OpCodes.Volatile);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<object, T>)read.CreateDelegate(typeof(Func<object, T>));
        }
        catch
        {
            // whatever stands in the way, the field goes unread
            return null;
        }
    }
#endif

    /// <summary>
    /// Writing the response has failed, or the server takes no more of it: ASP.NET takes the client for gone from here on.
    /// Called before what was being written is taken, which gives ASP.NET room to go on, as Kestrel cancels its tokens only
    /// later, on the thread pool.
    /// </summary>
    public void OnWriteFailed() => failed = true;

    /// <summary>
    /// The last of a response with a <c>Content-Length</c> is about to be written, to a client that is still there. From here on
    /// one that goes may have all of it, so that fails only a flush that begins later.
    /// </summary>
    public void OnLastWrite() => whole = true;

    /// <summary>
    /// ASP.NET asks whether the client is there, and hears <see cref="IsClientConnected"/>: see
    /// <see cref="NativeBridgeTable.IsClientConnected"/>.
    /// </summary>
    public bool OnIsClientConnected()
    {
        if (IsClientConnected)
            return true;

        OnToldGone();
        return false;
    }

    /// <summary>
    /// ASP.NET hears that nobody is there, so what it sends from here on is <see cref="ResponseChunk.ForNobody"/>. Not if it hears
    /// so only as it has closed the connection itself, or as writing the response has failed: what a close does to the response
    /// is for the <see cref="ResponseWriter"/> to decide, and after a failure nothing more is written as it is.
    /// </summary>
    void OnToldGone()
    {
        if (IsClientGone)
            toldGone = true;
    }

    /// <summary>
    /// ASP.NET's <c>Response.Close()</c>, queued behind the flushes before it, which are still to be written. The
    /// <see cref="ResponseWriter"/> decides what the close does to the response.
    /// </summary>
    public void Close()
    {
        closed = true;
        try
        {
            // refused only once the request has ended, when there is nothing left to close
            Chunks.Writer.TryWrite(new ResponseChunk() { Close = true });
        }
        catch
        {
            // a close that never gets there would leave a response that ASP.NET frames itself without its end
            Abort();
            throw;
        }
    }

    /// <summary>
    /// Takes one part of the response: see <see cref="NativeBridgeTable.Flush"/>. Whatever fails, the end of the request
    /// still ends the queue, and a response that misses something is aborted, never left to look whole.
    /// </summary>
    public unsafe int OnFlush(NativeFlush* flush)
    {
        ResponseChunk? chunk = null;
        var queued = false;
        try
        {
            chunk = new ResponseChunk();
            Read(flush, chunk);
            chunk.Remaining = chunk.BodyLength + chunk.FileLength;
            lock (queueLock)
            {
                // asked before the part is queued: from then on it may go out, and a client may well leave once it has what it came
                // for, which is no failure of the flush that brought it. The earlier parts of a flush may have gone out by the time
                // a later one comes, so what counts then is what became of those
                flushFailed = partway ? flushFailed || IsCutShort : !IsClientConnected;
                partway = flush->Room == IntPtr.Zero && flush->End == 0;
                chunk.ForNobody = toldGone;
                queued = Chunks.Writer.TryWrite(chunk);
                if (queued)
                {
                    queuedBytes += chunk.Remaining;
                    if (chunk.File != null)
                        queuedFiles++;
                }

                if (!queued || flushFailed)
                {
                    // ASP.NET hears only the answer to the last part of a flush, so all of its parts are of the response still
                    if (!partway)
                        OnToldGone();

                    return NativeBridgeTable.ClientGone;
                }

                // a file too: ASP.NET may change or delete it once its flush returns, as applications do with temporary ones
                if (flush->Room == IntPtr.Zero || (queuedBytes <= Full && queuedFiles == 0))
                    return NativeBridgeTable.GoOn;

                room ??= HandleDuplicate.OfEvent(flush->Room);
                room.Reset();
                roomAwaited = true;
                return NativeBridgeTable.Wait;
            }
        }
        catch
        {
            Abort();
            throw;
        }
        finally
        {
            if (!queued)
                chunk?.Dispose();

            if (flush->End != 0)
            {
                ReadError(flush);
                End();
            }
        }
    }

    /// <summary>
    /// What became of a flush that had to wait, once it has room: see <see cref="NativeBridgeTable.FinishFlush"/>.
    /// </summary>
    public int FinishFlush()
    {
        if (!IsCutShort)
            return NativeBridgeTable.GoOn;

        OnToldGone();
        return NativeBridgeTable.ClientGone;
    }

    /// <summary>
    /// Copies the error the end of the request hands over, if there is one. Throws nothing: one that can't be read goes
    /// untold.
    /// </summary>
    unsafe void ReadError(NativeFlush* flush)
    {
        try
        {
            if (flush->Error != null && flush->ErrorLength > 0)
            {
                ErrorStatus = flush->ErrorStatus;
                Error = new string(flush->Error, 0, flush->ErrorLength);
            }
        }
        catch
        {

        }
    }

    /// <summary>
    /// ASP.NET has ended the request: the queue ends with what is in it.
    /// </summary>
    void End()
    {
        try
        {
            // first, as once the queue has ended the middleware takes the body back
            Body?.Leave();
        }
        finally
        {
            Chunks.Writer.TryComplete();
        }
    }

    /// <summary>
    /// Copies a part of the response out of the .NET Framework side's memory.
    /// </summary>
    static unsafe void Read(NativeFlush* flush, ResponseChunk chunk)
    {
        chunk.End = flush->End != 0;
        if (flush->StatusCode < 0)
        {
            chunk.Failed = true;
            return;
        }

        if (flush->StatusCode != 0)
        {
            chunk.StatusCode = flush->StatusCode;
            if (flush->ReasonLength > 0)
            {
                var phrase = new ReadOnlySpan<char>(flush->Reason, flush->ReasonLength);
                if (IsReasonPhrase(phrase))
                    chunk.Reason = phrase.ToString();
            }

            chunk.Headers = ReadHeaders(new ReadOnlySpan<char>(flush->Headers, flush->HeadersLength));
        }

        if (flush->BodyLength > 0)
        {
            chunk.Body = ArrayPool<byte>.Shared.Rent(flush->BodyLength);
            chunk.BodyLength = flush->BodyLength;
            new ReadOnlySpan<byte>(flush->Body, flush->BodyLength).CopyTo(chunk.Body);
        }

        if (flush->File != IntPtr.Zero)
        {
            chunk.File = HandleDuplicate.OfFile(flush->File);
            chunk.FileOffset = flush->FileOffset;
            chunk.FileLength = flush->FileLength;
        }
    }

    /// <summary>
    /// Some of <paramref name="chunk"/> has been written: ASP.NET may go on once enough has.
    /// </summary>
    public void OnWritten(ResponseChunk chunk, int bytes)
    {
        lock (queueLock)
        {
            chunk.Remaining -= bytes;
            queuedBytes -= bytes;
            SetRoom();
        }
    }

    /// <summary>
    /// <paramref name="chunk"/> has been dealt with, written or not.
    /// </summary>
    public void OnTaken(ResponseChunk chunk)
    {
        chunk.Dispose();
        lock (queueLock)
        {
            queuedBytes -= chunk.Remaining;
            chunk.Remaining = 0;
            if (chunk.File != null)
                queuedFiles--;

            SetRoom();
        }
    }

    void SetRoom()
    {
        if (roomAwaited && queuedBytes <= Full / 2 && queuedFiles == 0)
        {
            roomAwaited = false;
            room!.Set();
        }
    }

    /// <summary>
    /// Ends a response that cannot be completed by aborting the connection, so that the client never takes it for a
    /// whole one; ASP.NET takes the client for gone from here on. The <see cref="ResponseWriter"/> hears of it by the queue, as
    /// middleware that keeps the response mustn't take it for a whole one either.
    /// </summary>
    void Abort()
    {
        closed = true;
        lifetime.Abort();
        Chunks.Writer.TryWrite(new ResponseChunk() { Failed = true });
    }

    /// <summary>
    /// Whether ASP.NET's status description can be the reason phrase: tabs, spaces and visible ASCII, RFC 9112's
    /// reason-phrase without obs-text. Kestrel 2.3 and 10 write the phrase as given, so a CR or LF would split the
    /// response; without one, Kestrel writes the standard phrase for the status.
    /// </summary>
    static bool IsReasonPhrase(ReadOnlySpan<char> phrase)
    {
        foreach (var c in phrase)
            if (c != '\t' && (c < ' ' || c > '~'))
                return false;

        return true;
    }

    /// <summary>
    /// Reads the header block straight out of the .NET Framework side's memory into alternating names and values.
    /// Each string is its length in chars as two chars, high half first, then its chars.
    /// </summary>
    static string[] ReadHeaders(ReadOnlySpan<char> headers)
    {
        var result = new List<string>();
        while (!headers.IsEmpty)
        {
            var length = headers.Length >= 2 ? (headers[0] << 16) | headers[1] : -1;
            if (length < 0 || length > headers.Length - 2)
                throw new InvalidOperationException("The response headers from ASP.NET are malformed.");

            result.Add(headers.Slice(2, length).ToString());
            headers = headers.Slice(2 + length);
        }

        if (result.Count % 2 != 0)
            throw new InvalidOperationException("The response headers from ASP.NET are malformed.");

        return result.ToArray();
    }

    /// <summary>
    /// Only once the request has ended, or was never accepted: the .NET Framework side must not hold the ID after.
    /// </summary>
    public void Free()
    {
        handle.Free();
        room?.Dispose();
    }

}
