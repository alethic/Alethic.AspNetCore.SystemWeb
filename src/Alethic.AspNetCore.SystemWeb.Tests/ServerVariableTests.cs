using System;
using System.Threading.Tasks;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The server variables ASP.NET can't work out itself, and has IIS for. Those that tell of TLS are in
/// <see cref="HttpsTests"/>, of a certificate in <see cref="ClientCertificateTests"/>, and of a user in
/// <see cref="WindowsUserTests"/>.
/// </summary>
public sealed class ServerVariableTests(SharedSiteFixture fixture) : IClassFixture<SharedSiteFixture>
{

    readonly SiteHost host = fixture.Host;

    [Fact]
    public async Task RequestHasThemAsFromIis()
    {
        using var connection = await RawConnection.OpenAsync(host.Address);
        await connection.SendAsync("GET /Variables.ashx HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n");
        var text = (await connection.ReadAsync(null)).Replace("\r\n", "\n");

        Assert.Equal("CGI/1.1", Lines.Get(text, "GATEWAY_INTERFACE"));
        Assert.Equal(connection.LocalPort.ToString(), Lines.Get(text, "REMOTE_PORT"));
        Assert.Equal("HTTP/1.1", Lines.Get(text, "SERVER_PROTOCOL"));
        Assert.Equal("off", Lines.Get(text, "HTTPS"));
        Assert.Equal("Alethic.AspNetCore.SystemWeb", Lines.Get(text, "SERVER_SOFTWARE"));

        // what IIS has here is the application's ID too
        var id = Lines.Get(await host.Client.GetStringAsync("/Echo.aspx"), "appId");
        Assert.StartsWith("SystemWeb/", id);
        Assert.Equal(id, Lines.Get(text, "APPL_MD_PATH"));

        // there is no site of IIS's, and its number 1 may be somebody else's
        Assert.Equal("", Lines.Get(text, "INSTANCE_ID"));
        Assert.Equal("", Lines.Get(text, "INSTANCE_META_PATH"));

        // nor is there a certificate, TLS, or a user
        foreach (var line in text.Split('\n'))
            if (line.StartsWith("CERT_", StringComparison.Ordinal) || line.StartsWith("HTTPS_", StringComparison.Ordinal) || line.StartsWith("AUTH_", StringComparison.Ordinal) || line.StartsWith("LOGON_", StringComparison.Ordinal))
                Assert.EndsWith(": ", line);
    }

}
