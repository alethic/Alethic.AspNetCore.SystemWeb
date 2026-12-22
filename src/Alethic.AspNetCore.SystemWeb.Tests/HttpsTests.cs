using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;

using Xunit;

#if NET
using System.Net.Quic;
#endif

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The test site over TLS: in HTTP/1.1, and on .NET 10, where Kestrel speaks them, in HTTP/2 and HTTP/3.
/// </summary>
public sealed class HttpsTests : IDisposable
{

    // issued by another, and each named in more than one part, so that the application can tell the names, and their order
    readonly TestCertificate issuer = new TestCertificate("CN=Example Issuing CA, O=Example", authority: true);
    readonly TestCertificate certificate;

    public HttpsTests() => certificate = new TestCertificate("CN=localhost, O=Example Server", issuer);

    public void Dispose()
    {
        certificate.Dispose();
        issuer.Dispose();
    }

    [Theory]
    [InlineData("1.1")]
#if NET
    [InlineData("2.0")]
    [InlineData("3.0")]
#endif
    public async Task RequestIsSecure(string version)
    {
        await using var host = await StartAsync(version);
        using var client = CreateClient(host, version);

        var text = await (await SendAsync(client, version, HttpMethod.Get, "/Variables.ashx?a=1")).Content.ReadAsStringAsync();

        Assert.Equal("https", host.Address.Scheme);
        Assert.Equal("True", Lines.Get(text, "isSecureConnection"));
        Assert.Equal(new Uri(host.Address, "/Variables.ashx?a=1").AbsoluteUri, Lines.Get(text, "url"));
        Assert.Equal("on", Lines.Get(text, "HTTPS"));
        Assert.Equal("1", Lines.Get(text, "SERVER_PORT_SECURE"));
        Assert.Equal(host.Address.Port.ToString(), Lines.Get(text, "SERVER_PORT"));
        Assert.Equal(version == "1.1" ? "HTTP/1.1" : "HTTP/" + version.Substring(0, 1), Lines.Get(text, "SERVER_PROTOCOL"));
        Assert.Equal(host.Address.Authority, Lines.Get(text, "HTTP_HOST"));
    }

    [Theory]
    [InlineData("1.1")]
#if NET
    [InlineData("2.0")]
    [InlineData("3.0")]
#endif
    public async Task ApplicationLearnsOfTheConnectionWhatTheServerTells(string version)
    {
        await using var host = await StartAsync(version);
        using var client = CreateClient(host, version);

        var text = await (await SendAsync(client, version, HttpMethod.Get, "/Variables.ashx")).Content.ReadAsStringAsync();

        // Kestrel tells on .NET 10, but not over HTTP/3; IIS does of every connection, also where no client has a certificate.
        // Names have their parts in the certificate's order, as IIS writes them
        var known = Environment.Version.Major >= 10 && version != "3.0";
        foreach (var prefix in new[] { "HTTPS_", "CERT_" })
        {
            Assert.Contains(Lines.Get(text, prefix + "KEYSIZE"), known ? new[] { "128", "256" } : new[] { "" });
            Assert.Equal(known ? "2048" : "", Lines.Get(text, prefix + "SECRETKEYSIZE"));
            Assert.Equal(known ? "O=Example, CN=Example Issuing CA" : "", Lines.Get(text, prefix + "SERVER_ISSUER"));
            Assert.Equal(known ? "O=Example Server, CN=localhost" : "", Lines.Get(text, prefix + "SERVER_SUBJECT"));
        }

        foreach (var name in new[] { "CERT_COOKIE", "CERT_FLAGS", "CERT_ISSUER", "CERT_SERIALNUMBER", "CERT_SUBJECT" })
            Assert.Equal((name, ""), (name, Lines.Get(text, name)));
    }

    [Theory]
    [InlineData("1.1")]
#if NET
    [InlineData("2.0")]
    [InlineData("3.0")]
#endif
    public async Task BodiesArriveWhole(string version)
    {
        await using var host = await StartAsync(version);
        using var client = CreateClient(host, version);

        // many TLS records, and many frames, either way
        var body = string.Concat(Enumerable.Range(0, 60_000).Select(i => (char)('a' + i % 26)));
        var text = await (await SendAsync(client, version, HttpMethod.Post, "/Echo.aspx", new StringContent(body))).Content.ReadAsStringAsync();

        Assert.Equal("POST", Lines.Get(text, "method"));
        Assert.Equal(body, Lines.Get(text, "body"));
    }

    [Theory]
    [InlineData("1.1")]
#if NET
    [InlineData("2.0")]
    [InlineData("3.0")]
#endif
    public async Task UploadsOfOneSessionDoNotHoldUpEachOther(string version)
    {
        // ASP.NET runs the requests of a session one at a time, and reads no body of those that wait. Over HTTP/2 and HTTP/3
        // what those have sent shares the connection with what the one that runs is still to send
        const int Count = 5;
        await using var host = await StartAsync(version);
        using var client = CreateClient(host, version);
        (await SendAsync(client, version, HttpMethod.Get, "/Session.aspx")).Dispose();

        var answers = await Task.WhenAll(Enumerable.Range(0, Count).Select(async _ =>
        {
            using var response = await SendAsync(client, version, HttpMethod.Post, "/Session.aspx", new ByteArrayContent(new byte[2_000_000]));
            return await response.Content.ReadAsStringAsync();
        }));

        Assert.All(answers, answer => Assert.Equal("2000000", Lines.Get(answer, "length")));
        Assert.Equal(Enumerable.Range(2, Count), answers.Select(answer => int.Parse(Lines.Get(answer, "count")!)).OrderBy(count => count));
    }

    [Theory(Timeout = 60_000)]
    [InlineData("1.1")]
#if NET
    [InlineData("2.0")]
    [InlineData("3.0")]
#endif
    public async Task FlushedOutputArrivesIncrementally(string version)
    {
        const int Count = 3;
        var token = TestContext.Current.CancellationToken;
        await using var host = await StartAsync(version);
        using var client = CreateClient(host, version);
        var steps = $"/Stepped.ashx?token={Guid.NewGuid():N}";

        // the handler writes each next line only once this one has been read, as in RequestTests
        using var response = await SendAsync(client, version, HttpMethod.Get, $"{steps}&count={Count}");
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var lines = new List<string>();
        while (await ReadLineAsync(reader, token) is { } line)
        {
            lines.Add(line);
            if (lines.Count < Count)
                await SendAsync(client, version, HttpMethod.Get, $"{steps}&release=1");
        }

        Assert.Equal(Enumerable.Range(1, Count).Select(i => $"chunk {i}").ToArray(), lines.ToArray());
    }

    static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken token)
    {
#if NET
        return await reader.ReadLineAsync(token);
#else
        return await reader.ReadLineAsync();
#endif
    }

    Task<SiteHost> StartAsync(string version)
    {
#if NET
        Assert.SkipUnless(version != "3.0" || QuicListener.IsSupported, "This version of Windows has no HTTP/3.");
#endif
        return SiteHost.StartAsync((app, site) => app.MapSystemWeb("/", site), listen: options =>
        {
#if NET
            if (version == "3.0")
                options.Protocols = HttpProtocols.Http3;
#endif
            options.UseHttps(certificate.Certificate);
        });
    }

    /// <summary>
    /// A client that trusts the test's certificate, and nothing else.
    /// </summary>
    HttpClient CreateClient(SiteHost host, string version)
    {
        var handler = new HttpClientHandler() { ServerCertificateCustomValidationCallback = (_, other, _, _) => other?.Thumbprint == certificate.Certificate.Thumbprint };
        return new HttpClient(handler) { BaseAddress = host.Address, Timeout = TimeSpan.FromSeconds(60) };
    }

    static async Task<HttpResponseMessage> SendAsync(HttpClient client, string version, HttpMethod method, string target, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, target) { Version = new Version(version), Content = content };
#if NET
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
#endif
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new Version(version), response.Version);
        return response;
    }

}
