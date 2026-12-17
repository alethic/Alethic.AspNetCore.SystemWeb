using System.Collections.Generic;
using System.Security.Principal;

using Microsoft.AspNetCore.Http;

#if NET
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
#endif

namespace Alethic.AspNetCore.SystemWeb.Interop;

/// <summary>
/// The server variables only the host knows the values of: how the user signed in and, on .NET 10, what TLS goes by on the
/// connection. Kestrel 2.3, on .NET Framework, tells nobody that.
/// </summary>
static class ServerVariables
{

    /// <summary>
    /// Adds those a request has, each as its name and its value.
    /// </summary>
    /// <param name="strings">The list to add them to.</param>
    /// <param name="context">The request.</param>
    /// <param name="user">The Windows account that signed in, if one did.</param>
    public static void AddTo(List<string> strings, HttpContext context, WindowsIdentity? user)
    {
        if (user != null)
        {
            // IIS has the name of the scheme here, whichever protocol the two then found
            var type = user.AuthenticationType ?? "";
            strings.Add("AUTH_TYPE");
            strings.Add(type == "Kerberos" ? "Negotiate" : type);
        }

#if NET
        if (context.Request.IsHttps)
            AddTls(strings, context);
#endif
    }

#if NET

    static readonly ConditionalWeakTable<X509Certificate, ServerCertificate> certificates = new ConditionalWeakTable<X509Certificate, ServerCertificate>();

    static void AddTls(List<string> strings, HttpContext context)
    {
#pragma warning disable SYSLIB0058 // the cipher suite, to be used instead, has this only in its name
        var keySize = context.Features.Get<ITlsHandshakeFeature>()?.CipherStrength ?? 0;
#pragma warning restore SYSLIB0058
        if (keySize > 0)
        {
            strings.Add("HTTPS_KEYSIZE");
            strings.Add(keySize.ToString(CultureInfo.InvariantCulture));
        }

        // not over HTTP/3, nor where something else than Kestrel has the connection
        if (context.Features.Get<ISslStreamFeature>()?.SslStream.LocalCertificate is { } certificate)
        {
            var server = certificates.GetValue(certificate, c => new ServerCertificate(c));
            strings.Add("HTTPS_SECRETKEYSIZE");
            strings.Add(server.KeySize);
            strings.Add("HTTPS_SERVER_ISSUER");
            strings.Add(server.Issuer);
            strings.Add("HTTPS_SERVER_SUBJECT");
            strings.Add(server.Subject);
        }
    }

    /// <summary>
    /// What the variables have of a certificate of the server's, worked out once for each.
    /// </summary>
    sealed class ServerCertificate
    {

        public ServerCertificate(X509Certificate certificate)
        {
            var whole = certificate as X509Certificate2 ?? new X509Certificate2(certificate);
            Issuer = whole.IssuerName.Decode(X500DistinguishedNameFlags.None);
            Subject = whole.SubjectName.Decode(X500DistinguishedNameFlags.None);

            using AsymmetricAlgorithm? key = whole.GetRSAPublicKey() ?? (AsymmetricAlgorithm?)whole.GetECDsaPublicKey();
            KeySize = key?.KeySize.ToString(CultureInfo.InvariantCulture) ?? "";
        }

        /// <summary>
        /// The issuer's name, as IIS writes names: in the order the certificate has their parts.
        /// </summary>
        public string Issuer { get; }

        public string Subject { get; }

        /// <summary>
        /// The size of the public key, in bits, or nothing if that isn't RSA or ECDSA.
        /// </summary>
        public string KeySize { get; }

    }

#endif

}
