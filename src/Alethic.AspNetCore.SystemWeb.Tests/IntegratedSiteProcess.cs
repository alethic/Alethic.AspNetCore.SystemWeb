using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// An integrated application in a process of its own, as a process starts one, once:
/// this suite's executable again, running <see cref="IntegratedSite"/>.
/// </summary>
sealed class IntegratedSiteProcess : IAsyncDisposable
{

    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    readonly Process process;
    readonly List<string> output = new List<string>();
    volatile HttpClient? client;
    readonly TaskCompletionSource<bool> started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource<bool> ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Starts a process that serves <paramref name="site"/>, and waits until it listens or has ended.
    /// </summary>
    public static Task<IntegratedSiteProcess> StartAsync(string site, params string[] arguments) => StartFromAsync(Executable, site, arguments);

    /// <summary>
    /// This suite's executable.
    /// </summary>
    public static string Executable => System.IO.Path.ChangeExtension(typeof(IntegratedSiteProcess).Assembly.Location, ".exe");

    /// <summary>
    /// Starts a process as <see cref="StartAsync"/> does, from a copy of this suite's executable.
    /// </summary>
    public static async Task<IntegratedSiteProcess> StartFromAsync(string executable, string site, params string[] arguments)
    {
        var process = new IntegratedSiteProcess(executable, site, arguments);
        await Within(Task.WhenAny(process.started.Task, process.ended.Task), process);
        return process;
    }

    IntegratedSiteProcess(string executable, string site, string[] arguments)
    {
        process = new Process()
        {
            StartInfo = new ProcessStartInfo()
            {
                FileName = executable,
                Arguments = $"{IntegratedSite.Command} \"{site.TrimEnd('\\')}\" {string.Join(" ", arguments)}",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
            },
        };
        process.OutputDataReceived += (s, e) => Receive(e.Data);
        process.Start();
        process.BeginOutputReadLine();
    }

    void Receive(string? line)
    {
        if (line == null)
        {
            ended.TrySetResult(true);
            return;
        }

        lock (output)
            output.Add(line);

        if (line.StartsWith(IntegratedSite.Listening, StringComparison.Ordinal))
        {
            client = new HttpClient(new HttpClientHandler() { UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = new Uri(line.Substring(IntegratedSite.Listening.Length)), Timeout = Timeout };
            started.TrySetResult(true);
        }
    }

    /// <summary>
    /// A client for the site, once it listens.
    /// </summary>
    public HttpClient Client => client ?? throw new InvalidOperationException($"The site's process did not start. It wrote:\n{Output}");

    /// <summary>
    /// What the process has written: what the host logged, and how it ended.
    /// </summary>
    public string Output
    {
        get
        {
            lock (output)
                return string.Join("\n", output);
        }
    }

    /// <summary>
    /// Has the host stop, as a service manager would, and waits for the process to end as one that was asked to.
    /// </summary>
    public Task StopAsync()
    {
        process.StandardInput.Close();
        return ExitsAsync(0);
    }

    /// <summary>
    /// Waits for the process to end, and fails with what it wrote if its exit code isn't <paramref name="code"/>.
    /// </summary>
    public async Task ExitsAsync(int code)
    {
        await Within(ended.Task, this);
        process.WaitForExit();
        if (process.ExitCode != code)
            Assert.Fail($"The site's process ended with exit code {process.ExitCode} instead of {code}. It wrote:\n{Output}");
    }

    static async Task Within(Task task, IntegratedSiteProcess process)
    {
        if (await Task.WhenAny(task, Task.Delay(Timeout)) != task)
            throw new TimeoutException($"The site's process did not get there in {Timeout}. It wrote:\n{process.Output}");
    }

    public ValueTask DisposeAsync()
    {
        client?.Dispose();
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (InvalidOperationException)
        {
            // ended since
        }

        process.WaitForExit();
        process.Dispose();
        return default;
    }

}
