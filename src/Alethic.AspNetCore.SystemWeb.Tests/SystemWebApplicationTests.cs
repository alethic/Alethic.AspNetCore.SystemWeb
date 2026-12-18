using System;
using System.Diagnostics;
using System.Threading.Tasks;

using Alethic.AspNetCore.SystemWeb.Interop;
using Alethic.AspNetCore.SystemWeb.Logging;

using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// When a request that finds no AppDomain has the application start in another.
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

        protected override HostSlot? CreateHost()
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

}
