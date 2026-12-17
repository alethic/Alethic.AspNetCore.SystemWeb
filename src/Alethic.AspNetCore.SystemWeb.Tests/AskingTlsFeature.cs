#if !NET

using System;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http.Features;

namespace Microsoft.AspNetCore.Server.HttpSys;

/// <summary>
/// Stands for the connection of HTTP.sys's server on .NET Framework, which asks the client for a certificate as soon as
/// somebody looks for one. The library knows it by its namespace; a test can't have the real one, as only an administrator
/// may have HTTP.sys serve over TLS.
/// </summary>
sealed class AskingTlsFeature : ITlsConnectionFeature
{

    public X509Certificate2? ClientCertificate
    {
        get => throw new InvalidOperationException("The client is asked for a certificate.");
        set => throw new NotSupportedException();
    }

    public Task<X509Certificate2?> GetClientCertificateAsync(CancellationToken cancellationToken) => Task.FromResult(ClientCertificate);

}

#endif
