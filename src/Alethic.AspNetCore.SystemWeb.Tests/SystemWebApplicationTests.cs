using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// When a request that finds no AppDomain has the application start in another; and what the log says of the errors ASP.NET
/// answers requests with.
/// </summary>
public sealed class SystemWebApplicationTests
{

    /// <summary>
    /// An application that gets no AppDomain.
    /// </summary>
    sealed class Application : SystemWebApplication
    {

        readonly Func<Application, HostSlot?> createHost;

        public Application(Func<Application, HostSlot?> createHost) :
            base("/", new SystemWebApplicationOptions() { PhysicalPath = AppContext.BaseDirectory }, new SystemWebLogs(NullLoggerFactory.Instance))
        {
            this.createHost = createHost;
        }

        public int Attempts { get; private set; }

        public void BackOffLong() => BackOff(RetryDelay);

        protected override HostSlot? CreateHost(bool starting)
        {
            Attempts++;
            return createHost(this);
        }

        protected override void OnCreateFailed(Exception exception, bool starting)
        {

        }

        protected override void OnCreated(HostSlot slot, bool starting, TimeSpan elapsed)
        {

        }

    }

    [Fact]
    public async Task RequestsLookForAnAppDomainOnceASecondWhileThereIsNone()
    {
        // as while the last one is still registered
        var application = new Application(_ => null);
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(2.5))
        {
            Assert.Null(await application.GetHostAsync());
            await Task.Delay(1);
        }

        Assert.InRange(application.Attempts, 2, 1 + (int)stopwatch.Elapsed.TotalSeconds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AttemptThatCameToNothingIsNotRepeatedForFiveSeconds(bool throws)
    {
        // whether it threw, or had several AppDomains go as they were created
        var application = new Application(application =>
        {
            if (throws)
                throw new NotSupportedException();

            application.BackOffLong();
            return null;
        });

        var stopwatch = Stopwatch.StartNew();
        if (throws)
            await Assert.ThrowsAsync<NotSupportedException>(async () => await application.GetHostAsync());

        while (application.Attempts < 2)
        {
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(30), "There was no other attempt in 30 seconds.");
            await Task.Delay(10);
            var error = await Record.ExceptionAsync(async () => Assert.Null(await application.GetHostAsync()));
            Assert.Equal(throws && application.Attempts == 2, error is NotSupportedException);
        }

        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 4.9, 30);
    }

    /// <summary>
    /// An application's failure is an Error once a minute at most, as the next within the minute is only counted. One that
    /// says the request was at fault, or whose client has gone, which may be why, is for Debug, each time: the client has
    /// gone as the server says, or as writing the response failed, before the server's tokens say so.
    /// </summary>
    [Theory]
    [InlineData(500, null, LogLevel.Error, 219)]
    [InlineData(404, null, LogLevel.Debug, 220)]
    [InlineData(500, "aborted", LogLevel.Debug, 221)]
    [InlineData(500, "write failed", LogLevel.Debug, 221)]
    public unsafe void ErrorAnsweredWithIsLoggedForWhatItSays(int status, string? clientGone, LogLevel level, int eventId)
    {
        const string Error = "System.InvalidOperationException: Thrown by the test.\r\n   at Failing.ProcessRequest()";
        var log = new LogCapture();
        var application = new Application(_ => null);
        for (var i = 0; i < 2; i++)
        {
            var context = new DefaultHttpContext();
            context.Request.Method = "GET";
            context.Request.Path = "/Failing.ashx";
            context.Response.StatusCode = 500;
            if (clientGone == "aborted")
                context.RequestAborted = new CancellationToken(true);

            var state = new RequestState(context, log.Requests);
            try
            {
                if (clientGone == "write failed")
                    state.OnWriteFailed();

                // the end of the request, as the .NET Framework side hands it over
                fixed (char* error = Error)
                {
                    var flush = new NativeFlush() { End = 1, Error = error, ErrorLength = Error.Length, ErrorStatus = status };
                    state.OnFlush(&flush);
                }

                Assert.Equal(Error, state.Error);
                application.OnFailed(state);
            }
            finally
            {
                state.Free();
            }
        }

        var logged = log.Records.Where(r => r.EventId.Id is 219 or 220 or 221).ToArray();
        Assert.Equal(eventId == 219 ? 1 : 2, logged.Length);
        Assert.All(logged, r =>
        {
            Assert.Equal(eventId, r.EventId.Id);
            Assert.Equal(level, r.Level);
            Assert.Contains(" GET /Failing.ashx", r.Message);
            Assert.Equal(Error, Assert.IsType<FrameworkException>(r.Exception).ToString());
        });
    }

    /// <summary>
    /// A request whose end hands over no error, as ASP.NET answered it without one, or the application cleared it.
    /// </summary>
    [Fact]
    public unsafe void RequestWithoutAnErrorIsNotLogged()
    {
        var log = new LogCapture();
        var application = new Application(_ => null);
        var state = new RequestState(new DefaultHttpContext(), log.Requests);
        try
        {
            var flush = new NativeFlush() { End = 1 };
            state.OnFlush(&flush);
            Assert.Null(state.Error);
            application.OnFailed(state);
        }
        finally
        {
            state.Free();
        }

        Assert.Empty(log.Records);
    }

}
