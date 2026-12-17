using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// A connection to the server on which a test sends its request and reads the response a part at a time, or stops halfway, as
/// no client class does. Text stands for bytes, one character each.
/// </summary>
sealed class RawConnection : IDisposable
{

    static readonly Encoding latin1 = Encoding.GetEncoding(28591);

    /// <summary>
    /// How long the server may take over the next part of what a test sends or reads.
    /// </summary>
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    readonly TcpClient client;
    readonly NetworkStream stream;

    RawConnection(TcpClient client)
    {
        this.client = client;
        stream = client.GetStream();
    }

    /// <summary>
    /// Connects to the server at <paramref name="address"/>. With <paramref name="slow"/>, little of what is sent has room on
    /// the way until it is read.
    /// </summary>
    public static async Task<RawConnection> OpenAsync(Uri address, bool slow = false)
    {
        var client = new TcpClient() { NoDelay = true };
        if (slow)
            client.ReceiveBufferSize = 8 * 1024;

        await client.ConnectAsync(address.Host, address.Port);
        return new RawConnection(client);
    }

    /// <summary>
    /// The port this end of the connection has.
    /// </summary>
    public int LocalPort => ((IPEndPoint)client.Client.LocalEndPoint!).Port;

    public async Task SendAsync(string text)
    {
        var data = latin1.GetBytes(text);
        await stream.WriteAsync(data, 0, data.Length);
    }

    /// <summary>
    /// Sends <paramref name="length"/> bytes of a body, a piece at a time, each once the last has gone, as a client does that
    /// reads its body from somewhere: Windows takes one large piece whole, whether or not the server does.
    /// </summary>
    public async Task SendBodyAsync(int length)
    {
        var piece = latin1.GetBytes(new string('x', 64 * 1024));
        for (var sent = 0; sent < length; sent += piece.Length)
        {
            var sending = stream.WriteAsync(piece, 0, Math.Min(piece.Length, length - sent));
            if (await Task.WhenAny(sending, Task.Delay(Patience)) != sending)
                throw new TimeoutException($"The server has taken no more than {sent} bytes of the body.");

            await sending;
        }
    }

    /// <summary>
    /// Reads until what this call has read ends with <paramref name="end"/>, or, with <c>null</c>, until the server closes the
    /// connection or resets it, which ends the read in any case.
    /// </summary>
    public Task<string> ReadAsync(string? end) => ReadAsync(received => end != null && EndsWith(received, end));

    /// <summary>
    /// Reads what there is, as soon as there is something.
    /// </summary>
    public Task<string> ReadSomeAsync() => ReadAsync(received => received.Length > 0);

    async Task<string> ReadAsync(Func<MemoryStream, bool> done)
    {
        var received = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (!done(received))
        {
            int count;
            try
            {
                // throws at once on .NET Framework if the connection was reset before the call
                var read = stream.ReadAsync(buffer, 0, buffer.Length);
                if (await Task.WhenAny(read, Task.Delay(Patience)) != read)
                    throw new TimeoutException($"The response has not ended, and no more of it comes after {received.Length} bytes.");

                count = await read;
            }
            catch (IOException)
            {
                break;
            }

            if (count == 0)
                break;

            received.Write(buffer, 0, count);
        }

        return latin1.GetString(received.GetBuffer(), 0, (int)received.Length);
    }

    static bool EndsWith(MemoryStream received, string end)
    {
        var start = (int)received.Length - end.Length;
        return start >= 0 && latin1.GetString(received.GetBuffer(), start, end.Length) == end;
    }

    /// <summary>
    /// Goes before the response has ended: in order, or by resetting the connection, as when the client's process ends.
    /// </summary>
    public void Leave(bool reset)
    {
        if (reset)
            client.LingerState = new LingerOption(true, 0);

        client.Close();
    }

    public void Dispose() => client.Dispose();

}
