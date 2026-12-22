<%@ WebHandler Language="C#" Class="CertificateHandler" %>

using System;
using System.Security.Cryptography;
using System.Web;

/// <summary>
/// Writes what ASP.NET has of the client's certificate. Of what is binary, its length and its hash.
/// </summary>
public class CertificateHandler : IHttpHandler
{

    public bool IsReusable
    {
        get { return true; }
    }

    public void ProcessRequest(HttpContext context)
    {
        HttpClientCertificate certificate = context.Request.ClientCertificate;
        HttpResponse response = context.Response;

        response.ContentType = "text/plain";
        response.Write("isPresent: " + certificate.IsPresent + "\n");
        response.Write("isValid: " + certificate.IsValid + "\n");
        response.Write("subject: " + certificate.Subject + "\n");
        response.Write("issuer: " + certificate.Issuer + "\n");
        response.Write("serialNumber: " + certificate.SerialNumber + "\n");
        response.Write("cookie: " + certificate.Cookie + "\n");
        response.Write("validFrom: " + certificate.ValidFrom.ToUniversalTime().ToString("s") + "\n");
        response.Write("validUntil: " + certificate.ValidUntil.ToUniversalTime().ToString("s") + "\n");
        response.Write("validKinds: " + certificate.ValidFrom.Kind + " " + certificate.ValidUntil.Kind + "\n");
        response.Write("encoding: " + certificate.CertEncoding + "\n");
        response.Write("certificate: " + Describe(certificate.Certificate) + "\n");
        response.Write("binaryIssuer: " + Describe(certificate.BinaryIssuer) + "\n");
        response.Write("publicKey: " + Describe(certificate.PublicKey) + "\n");
        response.Write("keySize: " + certificate.KeySize + "\n");
        response.Write("secretKeySize: " + certificate.SecretKeySize + "\n");
        response.Write("serverIssuer: " + certificate.ServerIssuer + "\n");
        response.Write("serverSubject: " + certificate.ServerSubject + "\n");
        response.Write("subjectO: " + certificate["SUBJECTO"] + "\n");
        response.Write("subjectOU: " + certificate["SUBJECTOU"] + "\n");
        response.Write("CERT_FLAGS: " + context.Request.ServerVariables["CERT_FLAGS"] + "\n");
    }

    static string Describe(byte[] bytes)
    {
        using (SHA256 sha256 = SHA256.Create())
            return bytes.Length + " " + BitConverter.ToString(sha256.ComputeHash(bytes)).Replace("-", "");
    }

}
