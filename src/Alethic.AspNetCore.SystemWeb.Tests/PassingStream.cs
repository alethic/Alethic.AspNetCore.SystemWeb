using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What middleware may put in the place of a response's body: passes on at once whatever is written to it. A write then
/// returns, or, given <paramref name="passed"/>, once that has, which is told how many bytes have been passed on.
/// </summary>
sealed class PassingStream(Stream inner, Func<int, Task>? passed = null) : Stream
{

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

    public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        await inner.WriteAsync(buffer, offset, count, cancellationToken);
        if (passed != null)
            await passed(count);
    }

}
