using System;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// A certificate made for a test, which nothing but the test trusts. Its key is on disk, in the user's profile, until it is
/// disposed, as Windows' TLS takes no other.
/// </summary>
public sealed class TestCertificate : IDisposable
{

    const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
    const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";

    public TestCertificate(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection() { new Oid(ServerAuthentication), new Oid(ClientAuthentication) }, false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());

        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var pfx = ephemeral.Export(X509ContentType.Pfx);
#if NET
        Certificate = X509CertificateLoader.LoadPkcs12(pfx, null);
#else
        Certificate = new X509Certificate2(pfx);
#endif
    }

    public X509Certificate2 Certificate { get; }

    public void Dispose() => Certificate.Dispose();

}
