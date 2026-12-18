using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Alethic.AspNetCore.SystemWeb.Shim;

/// <summary>
/// A client's certificate as IIS tells ASP.NET of it, worked out from the certificate.
/// </summary>
sealed class ClientCertificate
{

    /// <param name="data">The certificate, DER-encoded.</param>
    public ClientCertificate(byte[] data)
    {
        Data = data;

        using var certificate = new X509Certificate2(data);
        Subject = certificate.SubjectName.Decode(X500DistinguishedNameFlags.None);
        Issuer = certificate.IssuerName.Decode(X500DistinguishedNameFlags.None);
        BinaryIssuer = certificate.IssuerName.RawData;
        PublicKey = certificate.GetPublicKey();
        ValidFrom = certificate.NotBefore;
        ValidUntil = certificate.NotAfter;

        // the least significant byte comes first, and the cookie has it so
        var serialNumber = certificate.GetSerialNumber();
        SerialNumber = ToHex(serialNumber.Reverse().ToArray());

        // in the system's code page, with a '?' for what that hasn't, and not what looks like it
        var ansi = Encoding.GetEncoding(Encoding.Default.CodePage, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);
        using var sha256 = new SHA256Cng();
        Cookie = ToHex(sha256.ComputeHash(ansi.GetBytes(Issuer).Concat(serialNumber).ToArray())).Replace("-", "");
    }

    static string ToHex(byte[] bytes) => BitConverter.ToString(bytes).ToLowerInvariant();

    /// <summary>
    /// The certificate, DER-encoded.
    /// </summary>
    public byte[] Data { get; }

    /// <summary>
    /// The subject's name, its parts in the order the certificate has them.
    /// </summary>
    public string Subject { get; }

    /// <summary>
    /// The issuer's name, its parts in the order the certificate has them.
    /// </summary>
    public string Issuer { get; }

    /// <summary>
    /// The issuer's name, DER-encoded.
    /// </summary>
    public byte[] BinaryIssuer { get; }

    public byte[] PublicKey { get; }

    /// <summary>
    /// In local time, as <see cref="ValidUntil"/>.
    /// </summary>
    public DateTime ValidFrom { get; }

    public DateTime ValidUntil { get; }

    /// <summary>
    /// The serial number, as in <c>01-23-ab</c>.
    /// </summary>
    public string SerialNumber { get; }

    /// <summary>
    /// What tells the certificate from any other: a hash of its issuer and serial number.
    /// </summary>
    public string Cookie { get; }

}
