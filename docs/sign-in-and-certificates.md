# Windows sign-in and client certificates

The host signs Windows users in, with ASP.NET Core's Negotiate handler on Kestrel 10 or with HTTP.sys on either target,
and the application gets the account as it would from IIS. A client certificate reaches the application when the
server asks for it and lets it in, or when the host's middleware hands one on.

## Who does what

- **The host signs users in**, with its server or its middleware, and its server's settings ask for client
  certificates. IIS's `<windowsAuthentication>`, `<anonymousAuthentication>` and `<access sslFlags>` are not read.
- **The library hands ASP.NET the result**, as IIS would.
- **The account** is the first authenticated `WindowsIdentity` among the identities of the request's user,
  `HttpContext.User`, as the host's middleware leaves it before the mapping.
- **Other sign-ins:** a user the host signed in some other way, with a cookie or a JWT say, is anonymous to ASP.NET.
- **Forms authentication**, which the application does itself, works as ever.

## Kestrel on .NET 10, with Negotiate

ASP.NET Core's Negotiate handler is a package of its own. The project file is
[getting-started's](getting-started.md#a-net-10-host), with that package added:

```xml
<Project Sdk="Microsoft.NET.Sdk">

    <PropertyGroup>
        <TargetFramework>net10.0</TargetFramework>
        <OutputType>Exe</OutputType>
    </PropertyGroup>

    <ItemGroup>
        <FrameworkReference Include="Microsoft.AspNetCore.App" />
        <PackageReference Include="Alethic.AspNetCore.SystemWeb" Version="*-*" />
        <PackageReference Include="Microsoft.AspNetCore.Authentication.Negotiate" Version="10.0.16" />
    </ItemGroup>

    <!-- The classic ASP.NET application, copied beside the host. -->
    <ItemGroup>
        <Content Include="site\**\*" CopyToOutputDirectory="PreserveNewest" />
    </ItemGroup>

</Project>
```

There are two ways to use it. To have everyone sign in:

```csharp
// .NET 10
using System;
using System.IO;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
builder.Services.AddAuthorization(options => options.FallbackPolicy = options.DefaultPolicy);
builder.Services.AddSystemWeb();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
app.Run();
```

- **A request without credentials** gets 401 with `WWW-Authenticate: Negotiate`, and the browser signs in.
- **The fallback policy** is what covers the mapping. A mapping is middleware, not an endpoint (see
  [mapping](mapping.md#beside-aspnet-core-endpoints-and-middleware)), so `RequireAuthorization` can't be put on it.
  ASP.NET Core's `UseAuthorization` applies the fallback policy to a request that reaches no endpoint.

To let the application decide who must sign in, challenge whenever it answers 401:

```csharp
// .NET 10
using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
builder.Services.AddSystemWeb();

var app = builder.Build();
app.UseAuthentication();
app.Use((context, next) =>
{
    context.Response.OnStarting(() =>
        context.Response.StatusCode == 401 ? context.ChallengeAsync() : Task.CompletedTask);
    return next();
});
app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
app.Run();
```

The application refuses anonymous users where it wants a signed-in one, here under `admin`:

```xml
<configuration>
    <location path="admin">
        <system.web>
            <authorization>
                <deny users="?" />
            </authorization>
        </system.web>
    </location>
</configuration>
```

Requests are anonymous until the application answers one with 401. The middleware then adds Negotiate's challenge to
that answer, and the browser signs in and asks again.

## HTTP.sys, on either target

Kestrel 2.3 can't sign Windows users in, so a .NET Framework 4.8 host uses HTTP.sys. This `Program.cs` signs them in,
and lets the application decide who must:

```csharp
// .NET Framework 4.8
using System;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AuthenticationSchemes = Microsoft.AspNetCore.Server.HttpSys.AuthenticationSchemes;

static class Program
{
    static void Main()
    {
        var site = Path.Combine(AppContext.BaseDirectory, "site");

        new WebHostBuilder()
            .UseHttpSys(options =>
            {
                options.UrlPrefixes.Add("http://+:80/"); // as an administrator, or after netsh http add urlacl
                options.Authentication.Schemes = AuthenticationSchemes.Negotiate | AuthenticationSchemes.NTLM;
                options.Authentication.AllowAnonymous = true; // the application says who must sign in; false: everyone
                options.EnableResponseCaching = false;
            })
            .ConfigureLogging(logging => logging.AddConsole())
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app => app.MapSystemWeb("/", site))
            .Build()
            .Run();
    }
}
```

Its project file is the one in [servers](servers.md#httpsys), with the HTTP.sys package.

- **`Authentication.Schemes`** names the ways a browser may sign in: `Negotiate` and `NTLM`.
- **`AllowAnonymous = true`:** requests are anonymous until the application answers one with 401. HTTP.sys then adds
  its challenges, `WWW-Authenticate: Negotiate` and `WWW-Authenticate: NTLM`, and the browser signs in.
- **`AllowAnonymous = false`:** every request must sign in. HTTP.sys answers 401 itself until it does.
- **`EnableResponseCaching = false`** and the URL prefix: see [servers](servers.md#httpsys).
- **The alias:** `System.Net` has an `AuthenticationSchemes` too. In a file that also has `using System.Net;`, the bare
  name doesn't compile (CS0104), so the alias names the one meant.

On .NET 10, put the same `options` block in `builder.WebHost.UseHttpSys(options => { … })`, as
[servers](servers.md#httpsys) does. The file then needs the same alias, and `using Microsoft.AspNetCore.Hosting;`.

## What the application sees

```xml
<configuration>
    <system.web>
        <authentication mode="Windows" />
        <identity impersonate="true" />
        <authorization>
            <deny users="?" />
        </authorization>
    </system.web>
</configuration>
```

With this `web.config`, everyone must sign in, and the application's code runs as the user who did, though not in a task
that a page starts ([threads](threads.md#whose-context-a-page-runs-in)). `Windows` is ASP.NET's default authentication
mode, so the application has the account as its `User` without the `<authentication>` element too.

| What | Signed in | Nobody signed in |
| --- | --- | --- |
| `User.Identity.Name`, `User.Identity.IsAuthenticated`, in `Windows` authentication mode | the account, true | empty, false |
| `LOGON_USER`, `AUTH_USER`, `REMOTE_USER` | the account, as `DOMAIN\user` | empty |
| `AUTH_TYPE` | `Negotiate` or `NTLM`, as the browser signed in; a Kerberos sign-in shows as `Negotiate`. On Kestrel, see below | empty |
| `Request.LogonUserIdentity` | the account | the host process's account, not authenticated |
| The thread's account, without impersonation by the application or the host's middleware | the host's account | the host's account |
| The thread's account, with `<identity impersonate="true"/>` | the account | the host's account |

- **Under forms authentication,** `AUTH_TYPE` is `Forms`, and `AUTH_USER` and `REMOTE_USER` are the forms user's name.
  `LOGON_USER` is still the account the host signed in, or empty.
- **On Kestrel, `AUTH_TYPE` says what Negotiate settled on**, as the Negotiate handler names the account by that: `NTLM`
  for a browser that signed in with Negotiate and got NTLM, as one does with a computer outside a domain, where IIS and
  HTTP.sys say `Negotiate`. The handler doesn't tell how the browser signed in. A Kerberos sign-in shows as `Negotiate`,
  as under IIS.
- **The account lasts** as long as the application has the request.
- **An account whose name Windows can't resolve** shows as its SID.

## Anonymous requests, impersonation and file permissions

- **Anonymous requests run as the host's account.** There is no IUSR or application pool identity: the host's process
  takes their place.
- **If Windows won't give the library the host process's token**, anonymous requests get no account. The .NET
  Framework side then logs a Warning, under the category `Alethic.AspNetCore.SystemWeb.Shim`:
  `ASP.NET AppDomain {id} gets no account for requests without a signed-in user: ` followed by the exception.
- **ASP.NET checks file permissions** in `Windows` authentication mode. Its `FileAuthorizationModule` serves a file only
  to an account that may read it, a static file too. Methods other than GET, HEAD, POST and OPTIONS need write access
  as well.
- **With nobody signed in**, it checks the host's account. So a PUT or DELETE to an `.ashx` file that the host's account
  can't write gets 401.
- **A host that keeps files from some users by their permissions** must make everyone sign in. An anonymous request is
  checked as the host's account, which can read the application's folder.
- **Files in a response**, static ones and those `TransmitFile` or `WriteFile` sends, are opened as the account the
  thread impersonates at that moment. If that account can't read the file, the request fails with 500 and an empty
  body.
- **Impersonating a signed-in user** needs the host's account to hold the right "Impersonate a client after
  authentication". Services' accounts and administrators have it.
- **Middleware that impersonates**, with `WindowsIdentity.RunImpersonatedAsync` on .NET 10 or
  `WindowsIdentity.Impersonate` on .NET Framework, has the page run as that account on its request's thread, though by
  default not in a task the page starts, nor after an `await` that goes on on another thread: see
  [threads](threads.md#whose-context-a-page-runs-in).

To turn the file permission check off:

```xml
<configuration>
    <system.web>
        <httpModules>
            <remove name="FileAuthorization" />
        </httpModules>
    </system.web>
</configuration>
```

## Client certificates on Kestrel

This `Program.cs` asks every client for a certificate, on the HTTPS listener of
[servers](servers.md#kestrel-on-net-10), and lets in clients that send none:

```csharp
// .NET 10
using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(443, listen =>
    listen.UseHttps(StoreName.My, "www.example.com", allowInvalid: false, StoreLocation.LocalMachine,
        https => https.ClientCertificateMode = ClientCertificateMode.AllowCertificate)));
builder.Services.AddSystemWeb();

var app = builder.Build();
app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
app.Run();
```

```csharp
// .NET Framework 4.8
using System;
using System.IO;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static class Program
{
    static void Main()
    {
        var site = Path.Combine(AppContext.BaseDirectory, "site");

        new WebHostBuilder()
            .UseKestrel(kestrel => kestrel.Listen(IPAddress.Any, 443, listen =>
                listen.UseHttps(StoreName.My, "www.example.com", allowInvalid: false, StoreLocation.LocalMachine,
                    https => https.ClientCertificateMode = ClientCertificateMode.AllowCertificate)))
            .ConfigureLogging(logging => logging.AddConsole())
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app => app.MapSystemWeb("/", site))
            .Build()
            .Run();
    }
}
```

- **Kestrel asks only when `ClientCertificateMode` says so.** `AllowCertificate` asks, and `RequireCertificate` also
  turns away clients that send none.
- **The application gets whatever certificate Kestrel lets in:** one that Windows trusts, or one that the listener's
  `ClientCertificateValidation` accepts. The library doesn't check it again, so `IsValid` is true for every certificate
  the application gets.
- **Tested** over HTTP/1.1 on both targets, and over HTTP/2 and HTTP/3 on .NET 10.

On .NET 10, `ClientCertificateMode.DelayCertificate` has Kestrel ask only when something asks it to. The application
can't ask Kestrel, so the host's middleware asks, before the mapping. This one asks for requests under `/secure`:

```csharp
// .NET 10
using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenAnyIP(443, listen =>
{
    listen.Protocols = HttpProtocols.Http1;
    listen.UseHttps(StoreName.My, "www.example.com", allowInvalid: false, StoreLocation.LocalMachine,
        https => https.ClientCertificateMode = ClientCertificateMode.DelayCertificate);
}));
builder.Services.AddSystemWeb();

var app = builder.Build();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/secure"))
        await context.Connection.GetClientCertificateAsync();
    await next();
});
app.MapSystemWeb("/", Path.Combine(AppContext.BaseDirectory, "site"));
app.Run();
```

- **HTTP/1.1 only:** Kestrel asks late only over HTTP/1.1, so the listener's `Protocols` is `HttpProtocols.Http1`.
- **Elsewhere,** outside `/secure`, Kestrel doesn't ask for a certificate.

## Client certificates on HTTP.sys

On .NET Framework 4.8 the host's middleware hands the application the client's certificate:

```csharp
// .NET Framework 4.8
using System;
using System.IO;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

static class Program
{
    static void Main()
    {
        var site = Path.Combine(AppContext.BaseDirectory, "site");

        new WebHostBuilder()
            .UseHttpSys(options =>
            {
                options.UrlPrefixes.Add("https://+:443/");
                options.EnableResponseCaching = false;
            })
            .ConfigureLogging(logging => logging.AddConsole())
            .ConfigureServices(services => services.AddSystemWeb())
            .Configure(app =>
            {
                app.Use(async (context, next) =>
                {
                    var certificate = await context.Connection.GetClientCertificateAsync();
                    context.Features.Set<ITlsConnectionFeature>(
                        new TlsConnectionFeature { ClientCertificate = certificate });
                    await next();
                });
                app.MapSystemWeb("/", site);
            })
            .Build()
            .Run();
    }
}
```

- **Whether HTTP.sys asks** for a certificate depends on the port's certificate binding, which an administrator makes
  with `netsh http add sslcert`, or on `ClientCertificateMethod` (.NET 10 only).
- **On .NET Framework 4.8**, reading HTTP.sys's own TLS feature asks the client for its certificate again, each time.
  So the library doesn't read it. The host's middleware reads the certificate once, before the mapping, and hands it on
  as above.
- **On .NET 10** the library reads HTTP.sys's TLS feature as it is, and needs no middleware.
- **Client certificates on HTTP.sys are untested**, on both targets.

## A certificate forwarded by a proxy

The application gets whatever certificate the host's middleware sets as `ITlsConnectionFeature.ClientCertificate`
before the mapping. A host behind a proxy that forwards the client's certificate hands it on the same way, as in
[Client certificates on HTTP.sys](#client-certificates-on-httpsys). Take a certificate only from the proxy, as with its
other headers: see [reverse-proxies](reverse-proxies.md#the-rules). ASP.NET Core's `UseCertificateForwarding` is
untested here.

## What the application gets of a certificate

| `Request.ClientCertificate` | Server variable | Value |
| --- | --- | --- |
| `IsPresent` | `CERT_FLAGS` | true, and `1` |
| `IsValid` | | true |
| `Subject`, `Issuer` | `CERT_SUBJECT`, `CERT_ISSUER` | as IIS 10 gives them: in the certificate's own order, `O=Example, CN=client.example` for a subject that .NET shows as `CN=client.example, O=Example` |
| `SerialNumber` | `CERT_SERIALNUMBER` | lowercase pairs of hex digits joined by dashes, `64-92-12-d5-45-d9-31-3f` for .NET's `649212D545D9313F` |
| `Cookie` | `CERT_COOKIE` | IIS's hash of the issuer and serial number, as 64 hex digits |
| `ValidFrom`, `ValidUntil` | | in local time |
| `CertEncoding` | | `1` |
| `Certificate`, `BinaryIssuer`, `PublicKey` | | the certificate, its issuer's name and its public key, as bytes, as IIS gives them |
| `["SUBJECTO"]`, `["SUBJECTOU"]` and the subject's other fields | | each field's values; two OUs read `One;Two` |

These depend on the server and the protocol. Client certificates on HTTP.sys are untested.

| `Request.ClientCertificate` | Kestrel 10, HTTP/1.1 and HTTP/2 | Kestrel 10, HTTP/3 | Kestrel 2.3 | HTTP.sys (untested) |
| --- | --- | --- | --- | --- |
| `KeySize` | the cipher's strength in bits, such as 256 | 0 | 0 | on .NET 10 as on Kestrel 10; 0 on .NET Framework 4.8 |
| `SecretKeySize` | the size of the server certificate's key, such as 2048 | 0 | 0 | 0 |
| `ServerSubject`, `ServerIssuer` | the server certificate's subject and issuer | empty | empty | empty |

The server variables that go with them, `CERT_KEYSIZE` and the rest, are in
[the-request](the-request.md#server-variables).

- **Without a certificate**, `IsPresent` is false, and `CERT_FLAGS` is empty.
- **`CERT_COOKIE`** hashes the issuer's name in the system's ANSI code page, as IIS does. An issuer with characters
  outside ASCII gives another cookie on a machine with another code page.
