# web.config settings

ASP.NET reads an application's `web.config` as it does under IIS, and the settings in `<system.web>` work as ever. The
library reads a few of them itself, some act on hosting in ways worth knowing, and nothing reads `<system.webServer>`.

## How `web.config` is read

ASP.NET reads an application's `web.config` as it starts the application's AppDomain, as under IIS. The library itself
reads three settings of it, in that AppDomain, through ASP.NET's own configuration: `httpRuntime`'s
`appRequestQueueLimit`, the paths in `httpHandlers`, and, under `Overlapped`, `compilation`'s `optimizeCompilations`.

## Settings that matter here

The settings this chapter leaves out, the library doesn't read, and ASP.NET applies as ever.

### `httpRuntime`

| Attribute | Here |
| --- | --- |
| `targetFramework` | The version ASP.NET behaves as. Without it, ASP.NET behaves as 4.0. |
| `fcnMode` | Whether ASP.NET watches the application's files. With `Disabled`, it watches none, and a change recycles nothing; static files are still served as they are on disk. Under `Never`, ASP.NET watches none, whatever `fcnMode` says. See [recycling](recycling.md#never). |
| `waitChangeNotification`, `maxWaitChangeNotification` | How long ASP.NET waits for more changes before it recycles. The AppDomain serves meanwhile. |
| `appRequestQueueLimit` | How many requests may wait for a thread once the application has all the threads that `MaxConcurrentThreads` allows; 5000 by default. Further requests get 503, and the log has a Warning, once a minute at most. See [threads](threads.md#the-wait-queue). |
| `maxRequestLength` | ASP.NET's limit on a request's body, in KB; 4096 by default. A body over it gets 500, with ASP.NET's error page, `Maximum request length exceeded.`, when the application reads it, whether or not it has a `Content-Length`. The server's limit applies as well: Kestrel's `MaxRequestBodySize` is 30,000,000 bytes (about 28.6 MB) by default. See [request bodies](request-bodies.md#size-limits). |
| `executionTimeout` | How long a request may run before ASP.NET aborts its thread; 110 seconds by default. As ever, ASP.NET applies it only with `compilation`'s `debug` off, only to synchronous handlers, and checks every 15 seconds. See [threads](threads.md#threadabort-responseend-and-executiontimeout). |
| `requestPathInvalidCharacters` | Characters ASP.NET refuses in a path, with 400. `%` is one of them by default, so a path sent with `%25` in it is refused. Take `%` out of the list to serve such paths. Where the URL as sent has `%25`, an escaped slash (`%2F`) stays in the path as `%2F`, rather than separating segments. See [mapping](mapping.md#canonical-paths). |
| `enable` | With `false`, ASP.NET answers every request with 404. Under `Overlapped`, that counts as an answer to the warm-up URLs, so a copy turned off takes over. |
| `enableHeaderChecking` | With `false`, ASP.NET leaves control characters in header values. Kestrel refuses such a value, so the header is left out, and the rest of the response goes out. |
| `shutdownTimeout` | See [`hostingEnvironment`](#hostingenvironment). |

### `hostingEnvironment`

| Attribute | Here |
| --- | --- |
| `idleTimeout` | After this long without a request, ASP.NET unloads the AppDomain; by default it never does. The application starts again at its next request. |
| `shutdownTimeout` | How long ASP.NET waits for an AppDomain's work as it unloads it; 30 seconds by default. `httpRuntime` has a `shutdownTimeout` too, 90 seconds by default. A request still running when they run out isn't cut short: it ends in the AppDomain it began in, which unloads after it. |

The host's own `ShutdownTimeout` option is another thing: how long the host waits for the application's requests to
finish and its AppDomains to unload, when the host stops. See the [API reference](api.md#systemwebapplicationoptions).

### `compilation`

| Attribute | Here |
| --- | --- |
| `debug` | With `true`, ASP.NET doesn't apply `executionTimeout`. |
| `optimizeCompilations` | With `true`, an application set to `Overlapped` recycles as with `OnChange`: its old AppDomain unloads before a new one starts, as a new one would get the old one's code. The log has a Warning as the AppDomain starts: `The application in AppDomain {id} recycles as with OnChange, not Overlapped: its web.config turns on compilation's optimizeCompilations, with which a new AppDomain would get the code of the one still serving.` See [recycling](recycling.md#overlapped). |
| `numRecompilesBeforeAppRestart` | How many times ASP.NET compiles pages again before it recycles the application; 15 by default. Under `Never`, it doesn't recycle. |

### `trust`

Partial trust isn't supported: the AppDomain of an application in partial trust refuses the library, so the application
fails to start. See [a broken application after start](starting-and-stopping.md#a-broken-application-after-start).

| Attribute | Here |
| --- | --- |
| `level` | Anything but `Full` fails the application. With `StartImmediately`, the default, the mapping fails with a `NotSupportedException`: `The ASP.NET application for {VirtualPath} at {PhysicalPath} is in partial trust, which isn't supported: its AppDomain refuses the library. Its trust level must be Full.` The .NET Framework side's Error before it, `The ASP.NET AppDomain for {vp} at {pp} (host {token}) is in partial trust, which isn't supported: it refuses the library.`, has the refusal as its exception, a `SecurityException`. |
| `legacyCasModel` | `true` asks for the legacy CAS model. In full trust, `<trust level="Full" legacyCasModel="true" />`, the application serves as it does without it. With any other level it fails as above, and the refusal is a `FileLoadException` from a `PolicyException`: `Execution permission cannot be acquired.` |

### `sessionState`

| Attribute | Here |
| --- | --- |
| `mode` | `InProc`, the default, keeps session state in the application's AppDomain, so every recycle loses it, an `Overlapped` one included. See [what a recycle loses](recycling.md#what-a-recycle-loses). The other modes are not covered: see [the request](the-request.md#application-state-session-and-cache). |

### `customErrors`

| Attribute | Here |
| --- | --- |
| `mode` | `RemoteOnly`, the default, shows an error's detail to local requests only. Behind a reverse proxy on the same machine, every request is local, unless the host takes the client's address from the proxy's headers. See [reverse proxies](reverse-proxies.md). Under `Overlapped`, an error that `customErrors` hides still counts as an error for the warm-up URLs. |

### Windows sign-in

This `web.config` has the application's code run as the signed-in user, though not in a task that a page starts, and
turns ASP.NET's file permission check off:

```xml
<configuration>
    <system.web>
        <identity impersonate="true" />
        <httpModules>
            <remove name="FileAuthorization" />
        </httpModules>
    </system.web>
</configuration>
```

| Setting | Here |
| --- | --- |
| `authentication`'s `mode="Windows"`, ASP.NET's default | `User` is the Windows account that the host has signed in, or nobody. |
| `identity`'s `impersonate="true"` | The application's code runs as the signed-in account, though not in a task that a page starts: see [threads](threads.md#whose-context-a-page-runs-in). Without it, the code runs as the host's account, or on the request's thread as whom the host's middleware impersonates. |
| `authorization` | As ever. `<deny users="?" />` answers 401 to a request that nobody has signed in to, which the host can turn into a request to sign in. |
| The `FileAuthorization` module | ASP.NET checks that the signed-in account may read the file, or the host's account if nobody has signed in, and answers 401 if not. For methods other than `GET`, `HEAD`, `POST` and `OPTIONS`, it checks that the account may write to the file. `<remove name="FileAuthorization" />` in `httpModules` turns the checks off. |

The host signs users in: see [Windows sign-in and client
certificates](sign-in-and-certificates.md#anonymous-requests-impersonation-and-file-permissions).

### `httpHandlers`

| Setting | Here |
| --- | --- |
| Each handler's `path` | A segment with a dot in its name that a handler's `path` matches ends the request's file path, whether or not it is a file, and the rest of the path is path info. The catch-all `*` doesn't count. ASP.NET's own handlers count: `/Authentication_JSON_AppService.axd/IsLoggedIn` has the file path `/Authentication_JSON_AppService.axd` and the path info `/IsLoggedIn`. A folder with such a name still serves its files. |

### `appSettings`

| Key | Here |
| --- | --- |
| `aspnet:UseHostHeaderForRequestUrl` | With `true`, `Request.Url` takes its host and port from the request's `Host` header. Without it, `Request.Url` has the port the server listens on. Behind a reverse proxy, set it: see [reverse proxies](reverse-proxies.md#requesturl-and-the-forwarded-host). |

## Not read

Nothing reads `<system.webServer>`: there is no IIS, and this is ASP.NET's classic pipeline. In its place:

- **Modules and handlers** register in `<system.web>`, under `httpModules` and `httpHandlers`.
- **`defaultDocument`**: the host's `DefaultDocuments` option.
- **`requestFiltering`**: the host's `HiddenSegments` option hides `bin`, `App_Data` and ASP.NET's other special
  folders, and the server's limits take the place of `maxAllowedContentLength`.
- **IIS's authentication and `access`'s `sslFlags`**: the host signs users in, and asks for client certificates.

[Coming from IIS](differences-from-iis.md#what-replaces-iiss-settings-and-features) has what replaces each IIS setting
and feature.

## `App_Offline.htm`

An `App_Offline.htm` in the application's folder does this, by the application's `Recycling`:

| `Recycling` | Effect |
| --- | --- |
| `OnChange` | ASP.NET takes the application offline: requests get the file, with 503, until it goes. |
| `Overlapped` | The AppDomain unloads at once, without waiting for another, and requests get the file, with 503. |
| `Never` | None, once the application has started. If the file is there at the application's first request, ASP.NET answers with it, with 503, and ends the application about 10 seconds later. The next request starts the application again, which looks for the file again. |

See [recycling](recycling.md#app_offlinehtm-in-each-mode).
