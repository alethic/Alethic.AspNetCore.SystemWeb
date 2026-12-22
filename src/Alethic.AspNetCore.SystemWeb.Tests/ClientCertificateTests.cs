using System;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

using Xunit;

#if NET
using System.Net;
using System.Net.Quic;
#endif

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What an application learns of a client's certificate: the same as from IIS.
/// </summary>
public sealed class ClientCertificateTests : IDisposable
{

    /// <summary>
    /// A certificate whose names are all ASCII.
    /// </summary>
    const string Plain = """
        MIIDXjCCAkagAwIBAgIIASNFZ4mrze8wDQYJKoZIhvcNAQELBQAwSzELMAkGA1UEBhMCVVMxEzARBgNVBAoTCkV4YW1wbGUgQ0ExEDAOBgNVBAsT
        B0lzc3VpbmcxFTATBgNVBAMTDEV4YW1wbGUgUm9vdDAeFw0yNjEyMTYwMTAyMDNaFw0yNzAxMDUwNDA1MDZaMHoxCzAJBgNVBAYTAlVTMQ4wDAYD
        VQQIEwVUZXhhczEPMA0GA1UEBxMGQXVzdGluMRUwEwYDVQQKEwxFeGFtcGxlLCBPcmcxDDAKBgNVBAsTA09uZTEMMAoGA1UECxMDVHdvMRcwFQYD
        VQQDEw5jbGllbnQuZXhhbXBsZTCCASIwDQYJKoZIhvcNAQEBBQADggEPADCCAQoCggEBANpDhbrdK3++/vJOwLs59fAGAbK99A5BhcwLnV1Hdhkd
        YW6NgioU+vl6dUjFLINJBEUw+E2b5YTPdwKoX1c3Gsz+bT6TIKAOgM7YE5uCOgG1DhM1c73dH6EDegmGgF3ztm9hPlnw+XOZ4A+zVv4yxuZnWqk1
        4CMpDTMfGKK4uJN2+/pEXanwGCOXxOBQ79Z+fwCusdCoY8DmjZR5C0/R6kBEkZzH3GdbBfkL8Pf3p7EvF6U3G1Y15rpkLvrZUNyrmhiWhr+A+3Nl
        70x81VLP/J8dlL5zXO3UzHF/3O8GScid9SvvOuSCyz5ZP2UFMEh/Bn3LyaNkrKqYt31+c88Agk0CAwEAAaMXMBUwEwYDVR0lBAwwCgYIKwYBBQUH
        AwIwDQYJKoZIhvcNAQELBQADggEBADfh6KYF5HF3jGVZCixWfI+77isP3/Z4MWYE5XiI3GpHIzgghv7xaLGEZiLXdKHn3EhiG3zp1da0Afk0WzWJ
        vBLN8lNeklTiKDZ+w47Ajf2ebNzA7XGoVCh/CjUMJbodEnxM7XaWyWuSbyDPKMGOtkrf9+4jxl/coDrBBO/g2ztiDU/bET5Gxyg90SIus4WOY8NU
        56dmbgYYRGL/dGrL05vV92f6euGCu4kBhB5DMqOYTl6EBu+hTbhVyFfFQ+432LIs2JhPnTMJ8QHsBtiynXh1L/VCHZ5E19WKVy/kogEAHfSpQypi
        sYSVr8i2XrEfjlYtqtg8U0WHzGgwiHWWYUQ=
        """;

    /// <summary>
    /// One whose names have characters that code page 1252 has and ASCII hasn't, and some that neither has, and whose serial
    /// number starts with a bit that takes another byte before it.
    /// </summary>
    const string Other = """
        MIIEHDCCAwSgAwIBAgIFAP4BAgAwDQYJKoZIhvcNAQELBQAwgZwxCzAJBgNVBAYTAlVTMRMwEQYDVQQKEwpFeGFtcGxlIENBMQ8wDQYDVQQJEwYx
        IE1haW4xHTAbBgkqhkiG9w0BCQEWDmNhQGV4YW1wbGUuY29tMQowCAYDVQQLEwFYMQ0wCwYDVQQLEwRBLCBCMS0wKwYDVQQDHiQAQiCsAQEAYwBr
        AGUAcgBlAGkAIABSAG8AbwB0ACAmAwAgAUEwHhcNMjYxMjE2MDEwMjAzWhcNMjcwMTA1MDQwNTA2WjCB6DELMAkGA1UEBhMCVVMxDjAMBgNVBAgT
        BVRleGFzMQ8wDQYDVQQHEwZBdXN0aW4xFTATBgNVBAoTDEV4YW1wbGUsIE9yZzEMMAoGA1UECxMDT25lMQwwCgYDVQQLEwNUd28xFzAVBgoJkiaJ
        k/IsZAEZFgdleGFtcGxlMQswCQYDKgMEEwJ6ejELMAkGA1UEDBMCRHIxCjAIBgNVBAQTAVIxDTALBgNVBCoeBABKAPwxHDAaBgkqhkiG9w0BCQEW
        DWpAZXhhbXBsZS5jb20xGTAXBgNVBAMeEABKAPwAcgBnAGUAbgAgJgMwggEiMA0GCSqGSIb3DQEBAQUAA4IBDwAwggEKAoIBAQDBTNcij/rCMvNP
        qAgQOKA/cetF3BXKHNmwkPIt5sKtvy2izjtLRe1QsiuRWHL/v+WkPgZON7IvWffQHLuhzcvTf4NvUWfP/Y3otJt+mQJcExwfKLED+rTbKe2amTfw
        51D8q4QYuSezeji7Vvv4k6dUYqLIcnMzBLgsP8e0FFEcK/XUHzNAseM9asW6fSeaEzSA0GsfPlumdOxGQg18BcCw9xtQqpciU0QDBnSutIk8hNCx
        Mn7uMZfO0XGd2ffHqRncUIDtVna80v5wvU6aF44oczx0YqtFS+oJ4+NApPsfokKJjFTb+t3NdHeBOYKODDeBOaqqgWgORIFOEgbmYZktAgMBAAGj
        FzAVMBMGA1UdJQQMMAoGCCsGAQUFBwMCMA0GCSqGSIb3DQEBCwUAA4IBAQA5s1sBJbaQWh9pNgqyg2RUm2P5H9Igf0e21GHYuukwmDOnxP/S4gqH
        0h6EJob957mdm86GOUby6O6p/ZadZ9WkkwKJphpNhQOlBi9/yJUk5BzEqjTy751XQAipuVdhZcvQoTNYeu/zWOzAOrpPkh0KscMShsQGAEuFl0Vx
        BAu8+ZDvyn+eSKfhTNGklkGoWEpxZImaXmPCnlCY48UE/a0V2j50ZgQ727jUryYB/wBPxcdmbFetpwVXP8zzTemU2qCEL6ZQmOv1Rddhwe8F6BLw
        KdAhydgqxCToID32IotxoNdqs0jVoJnblQFt0LROFdZ//TcDTIQoMtrF1yJ/RNiX
        """;

    /// <summary>
    /// What IIS 10 told an application, as Certificate.ashx writes it, of a client that came with each of the two above.
    /// </summary>
    public static readonly TheoryData<string, int?, string> FromIis = new TheoryData<string, int?, string>()
    {
        {
            Plain,
            null,
            """
            subject: C=US, S=Texas, L=Austin, O="Example, Org", OU=One, OU=Two, CN=client.example
            issuer: C=US, O=Example CA, OU=Issuing, CN=Example Root
            serialNumber: 01-23-45-67-89-ab-cd-ef
            cookie: 0b34fa1748844d76f0fe92ddb82d3eb995ba7716075c034c56220644a38f8215
            validFrom: 2026-12-16T01:02:03
            validUntil: 2027-01-05T04:05:06
            encoding: 1
            certificate: 866 A43BD75D5F43D36DFABBCE12873005E4C365D6DF7EF0256016761E1FFDC3F5A4
            binaryIssuer: 77 48C81D119663328A452284F5081614459876E50D6B384B4A4E935A7FFCE07CB1
            publicKey: 270 D43F91727C9FC94368021E1FE3AA955B5C9CD478AAEF761D465DBC5E8CFB07CF
            subjectO: Example, Org
            subjectOU: One;Two
            """
        },
        {
            Other,
            1252,
            """
            subject: C=US, S=Texas, L=Austin, O="Example, Org", OU=One, OU=Two, DC=example, OID.1.2.3.4=zz, T=Dr, SN=R, G=Jü, E=j@example.com, CN=Jürgen ☃
            issuer: C=US, O=Example CA, STREET=1 Main, E=ca@example.com, OU=X, OU="A, B", CN=B€āckerei Root ☃ Ł
            serialNumber: 00-fe-01-02-00
            cookie: 9b0fe50380f43374540a4b5a369bc7c7fcbd9a9d42bd7cbae972b936fa08cf4c
            validFrom: 2026-12-16T01:02:03
            validUntil: 2027-01-05T04:05:06
            encoding: 1
            certificate: 1056 185B374FF5FACF9617225A1871CB141FDDB59094321603C43286AB7BF73F610F
            binaryIssuer: 159 4D7DC4093461BE3E357A71A6C535A8BB23B3979F78F794951E45822F8588AFAF
            publicKey: 270 82263A8873B3106768D4EFBE4E96C59A303ADC80EE649057900CB1C76109426B
            subjectO: Example, Org
            subjectOU: One;Two
            """
        },
    };

    readonly TestCertificate server = new TestCertificate("CN=localhost");
    readonly TestCertificate client = new TestCertificate("CN=client.example, O=Example");

    public void Dispose()
    {
        server.Dispose();
        client.Dispose();
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    static extern int GetACP();

    /// <param name="certificate">The certificate.</param>
    /// <param name="codePage">The system's code page, if the cookie depends on it.</param>
    /// <param name="expected">What IIS says.</param>
    [Theory]
    [MemberData(nameof(FromIis))]
    public async Task ApplicationLearnsWhatIisWouldTellIt(string certificate, int? codePage, string expected)
    {
        Assert.SkipUnless(codePage == null || codePage == GetACP(), $"The cookie is of IIS on a system with code page {codePage}.");

        // as a server does, or middleware that has the certificate from a proxy
        using var certificateOfClient = Load(certificate);
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use((context, next) =>
            {
                context.Features.Set<ITlsConnectionFeature>(new TlsConnectionFeature() { ClientCertificate = certificateOfClient });
                return next();
            });
            app.MapSystemWeb("/", site);
        });

        var text = await host.Client.GetStringAsync("/Certificate.ashx");
        Assert.Equal("True", Lines.Get(text, "isPresent"));
        Assert.Equal("True", Lines.Get(text, "isValid"));
        Assert.Equal("1", Lines.Get(text, "CERT_FLAGS"));

        // in local time, as IIS has them of DateTime.FromFileTime
        Assert.Equal("Local Local", Lines.Get(text, "validKinds"));
        foreach (var line in expected.Replace("\r", "").Split('\n'))
            Assert.Contains(line, text.Split('\n'));
    }

    static X509Certificate2 Load(string certificate)
    {
        var data = Convert.FromBase64String(certificate);
#if NET
        return X509CertificateLoader.LoadCertificate(data);
#else
        return new X509Certificate2(data);
#endif
    }

    [Theory]
    [InlineData("1.1", true)]
    [InlineData("1.1", false)]
#if NET
    [InlineData("2.0", true)]
    [InlineData("3.0", true)]
#endif
    public async Task CertificateTheServerTookReachesTheApplication(string version, bool sent)
    {
#if NET
        Assert.SkipUnless(version != "3.0" || QuicListener.IsSupported, "This version of Windows has no HTTP/3.");
#endif
        await using var host = await SiteHost.StartAsync((app, site) => app.MapSystemWeb("/", site), listen: options =>
        {
#if NET
            if (version == "3.0")
                options.Protocols = HttpProtocols.Http3;
#endif
            options.UseHttps(https =>
            {
                https.ServerCertificate = server.Certificate;
                https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                https.ClientCertificateValidation = (certificate, _, _) => certificate.Thumbprint == client.Certificate.Thumbprint;
            });
        });

        var text = await GetAsync(host, version, sent);
        if (sent)
        {
            Assert.Equal("True", Lines.Get(text, "isPresent"));
            Assert.Equal("O=Example, CN=client.example", Lines.Get(text, "subject"));
            Assert.Equal(string.Join("-", Enumerable.Range(0, client.Certificate.SerialNumber.Length / 2).Select(i => client.Certificate.SerialNumber.Substring(i * 2, 2).ToLowerInvariant())), Lines.Get(text, "serialNumber"));

            // which Kestrel tells on .NET 10, but not over HTTP/3
            var known = Environment.Version.Major >= 10 && version != "3.0";
            Assert.Equal(known ? "2048" : "0", Lines.Get(text, "secretKeySize"));
            Assert.Equal(known ? "CN=localhost" : "", Lines.Get(text, "serverSubject"));
            Assert.Equal(known ? "CN=localhost" : "", Lines.Get(text, "serverIssuer"));
            Assert.Contains(Lines.Get(text, "keySize"), known ? new[] { "128", "256" } : new[] { "0" });
        }
        else
        {
            Assert.Equal("False", Lines.Get(text, "isPresent"));
            Assert.Equal("", Lines.Get(text, "subject"));
            Assert.Equal("", Lines.Get(text, "cookie"));
            Assert.Equal("", Lines.Get(text, "CERT_FLAGS"));
        }
    }

#if NET
    [Fact]
    public async Task CertificateTheHostAsksForLateReachesTheApplication()
    {
        await using var host = await SiteHost.StartAsync((app, site) =>
        {
            app.Use(async (context, next) =>
            {
                await context.Connection.GetClientCertificateAsync();
                await next();
            });
            app.MapSystemWeb("/", site);
        }, listen: options =>
        {
            options.Protocols = HttpProtocols.Http1;
            options.UseHttps(https =>
            {
                https.ServerCertificate = server.Certificate;
                https.ClientCertificateMode = ClientCertificateMode.DelayCertificate;
                https.AllowAnyClientCertificate();
            });
        });

        Assert.Equal("O=Example, CN=client.example", Lines.Get(await GetAsync(host, "1.1", sent: true), "subject"));
    }
#endif

    async Task<string> GetAsync(SiteHost host, string version, bool sent)
    {
        using var handler = new HttpClientHandler() { ServerCertificateCustomValidationCallback = (_, other, _, _) => other?.Thumbprint == server.Certificate.Thumbprint };
        if (sent)
            handler.ClientCertificates.Add(client.Certificate);

        using var http = new HttpClient(handler) { BaseAddress = host.Address, Timeout = TimeSpan.FromSeconds(60) };
        using var request = new HttpRequestMessage(HttpMethod.Get, "/Certificate.ashx") { Version = new Version(version) };
#if NET
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
#endif
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal(new Version(version), response.Version);
        return await response.Content.ReadAsStringAsync();
    }

}
