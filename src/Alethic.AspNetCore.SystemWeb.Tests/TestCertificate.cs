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

    /// <param name="subject">The certificate's subject.</param>
    /// <param name="issuer">The certificate that signs it, one made with <paramref name="authority"/>; or <c>null</c> for it
    /// to sign itself.</param>
    /// <param name="authority">Whether it may sign others.</param>
    public TestCertificate(string subject, TestCertificate? issuer = null, bool authority = false)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (authority)
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection() { new Oid(ServerAuthentication), new Oid(ClientAuthentication) }, false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());

        using var ephemeral = issuer == null ? request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30)) : Issue(request, key, issuer.Certificate);
        var pfx = ephemeral.Export(X509ContentType.Pfx);
#if NET
        Certificate = X509CertificateLoader.LoadPkcs12(pfx, null);
#else
        Certificate = new X509Certificate2(pfx);
#endif
    }

    /// <summary>
    /// Has <paramref name="issuer"/> sign the certificate, valid for as long as the issuer is.
    /// </summary>
    static X509Certificate2 Issue(CertificateRequest request, RSA key, X509Certificate2 issuer)
    {
        var serialNumber = new byte[8];
        using (var random = RandomNumberGenerator.Create())
            random.GetBytes(serialNumber);
        serialNumber[0] = (byte)(serialNumber[0] & 0x3F | 0x40); // positive, and as short as its encoding can be

        using var issued = request.Create(issuer, issuer.NotBefore, issuer.NotAfter, serialNumber);
        return issued.CopyWithPrivateKey(key);
    }

    public X509Certificate2 Certificate { get; }

    public void Dispose() => Certificate.Dispose();

}
