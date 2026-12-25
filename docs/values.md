# Values from the host

A page runs in the application's AppDomain, and sees nothing of the host's request but what the request itself carries:
its URL, headers and body, and the Windows account or client certificate that signed it in. What else the host knows
about a request, such as the user that its own authentication signed in, the tenant or the request's ID, it can give the
application as request values, which a page finds in its request's `HttpContext.Items`. What the host knows that is the
application's rather than a request's, such as its environment or a setting from the host's configuration, it can give
as application values, which the application finds in its AppDomain's data.

## Request values

```csharp
app.MapSystemWeb("/legacy", @"C:\sites\legacy", options =>
{
    options.RequestValues["Legacy.UserId"] = context => context.User.FindFirst("sub")?.Value;
    options.RequestValues["Legacy.RequestId"] = context => context.TraceIdentifier;
});
```

```csharp
// in the application
var userId = (string)HttpContext.Current.Items["Legacy.UserId"];   // null when no one is signed in
```

- **Each is a function of the host's `HttpContext`,** under a name. It runs once for each request that goes to
  ASP.NET, and what it returns is put in that request's `Items`, under its name, before ASP.NET runs any of the
  application's code for the request.
- **A function that returns `null` puts nothing there:** `Items.Contains(name)` is false. A `Nullable<T>` boxes to its
  value or to `null`, so `context => (int?)id` gives an `int` or nothing.
- **Names are compared ordinally,** so case matters, as `Items` compares them. An empty name fails the mapping. Give
  them a prefix of the host's own, as `Legacy.` above: ASP.NET and the application's libraries keep items of their own
  in `Items`.
- **The application needs nothing new.** It reads `Items` with the framework alone, and never references the library.
- **Set them in `configure`.** The mapping copies the dictionary: what changes it later does nothing.

### When a function runs

- **In the mapping's middleware,** on the server's thread that brings the request, once the middleware has the path that
  goes to ASP.NET, and before it reads any of the request's body or waits for an AppDomain. A request that then gets 503,
  as no AppDomain is ready, has run them, and so has one that ASP.NET answers itself, with why it could not initialize
  the application or with an `App_Offline.htm`.
- **Not for the 301, 400 and 404 that the middleware answers itself,** for a folder without its `/` or a hidden segment
  say: see [what a mapping answers by itself](mapping.md#what-a-mapping-answers-by-itself).
- **Not for a warm-up request,** under `Overlapped`: a new AppDomain's warm-ups carry no request values. See
  [a page to warm up with](recycling.md#a-page-to-warm-up-with).

A function may read anything of the host's request but its body, which the library reads next: the user, the headers,
the connection, `Items` and `RequestServices`. It must not write the response. It is synchronous: a host that needs to
await something does so in middleware before the mapping, and leaves the result in the host's `HttpContext.Items` for
the function to read.

The first request of an AppDomain runs `Application_Start` before its page, and a request that needs a new
`HttpApplication` runs the modules' `Init`. Code there sees that request's values in `Items`. What is the application's
rather than a request's belongs in its [application values](#application-values).

## Application values

```csharp
app.MapSystemWeb("/legacy", @"C:\sites\legacy", options =>
{
    options.ApplicationValues["Legacy.Environment"] = app.Environment.EnvironmentName;
    options.ApplicationValues["Legacy.ReportsUrl"] = app.Configuration["Reports:Url"];
});
```

```csharp
// in the application, from Application_Start on
var reportsUrl = (string)AppDomain.CurrentDomain.GetData("Legacy.ReportsUrl");
```

- **Each is a value, under a name.** The library publishes it as data of each AppDomain of the application's, with
  `AppDomain.SetData`, as it creates the AppDomain: before ASP.NET runs `Application_Start`, and before any request,
  a warm-up's included.
- **A `null` value puts nothing there:** `GetData(name)` is `null` as for a name never given.
- **Names are compared ordinally,** as `GetData` compares them. An empty name fails the mapping, and so does a name that
  ASP.NET or the .NET Framework keeps an AppDomain's own data or settings under: `APPBASE`, `DataDirectory` and the
  others that [the API reference](api.md#applicationvalues) lists. So does any name that begins with `.`, since those
  are kept for ASP.NET's own. Give the host's names a prefix of its own, as `Legacy.` above.
- **Each AppDomain gets its own copies,** made from the values as they were at the mapping. What the application does to
  one in an AppDomain stays in that AppDomain: the next, after a recycle, gets the host's values again.
- **The application needs nothing new.** It reads its AppDomain's data with the framework alone.
- **Set them in `configure`.** The mapping copies the dictionary, and checks each value: what changes it later does
  nothing.

### What doesn't see them

ASP.NET runs some of the application's code as it creates the AppDomain, before the library has anything in it: the
`PreApplicationStartMethod` of each assembly in `bin`, and `AppInitialize` in `App_Code`. That code sees none of the
values. `Application_Start` is the first of the application's code that does.

A name that the application's start-up code has given data of its own by then fails the AppDomain's creation: the
library never overwrites what the application has set.

## What crosses

The application's AppDomain is not the host's, so it gets a copy of each value. No object crosses by reference: the
host's `HttpContext`, its services and its `ClaimsPrincipal` stay on the host's side.

**The simple kinds** the library copies itself, on either target:

| The host gives | The application gets |
| --- | --- |
| `string` | the same string |
| `bool`, `char`, `sbyte`, `byte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong` | the same type and value |
| `float`, `double` | the same bits, a NaN's included |
| `decimal` | the same value, with its scale |
| `DateTime` | the same ticks and `Kind`, and for a local time in the hour that a fall back repeats, the same pass through it |
| `DateTimeOffset` | the same clock time and offset |
| `TimeSpan`, `Guid` | the same value |
| `byte[]` | a copy |

A value matches by its exact type: an enum, or an array of another kind, is not one of them.

**Anything else** crosses through BinaryFormatter: the host serializes it, and the application's AppDomain deserializes
it. A request value does both for each request. An application value is serialized once, at the mapping, and
deserialized once in each AppDomain.

- **Its type must load in the application's AppDomain,** from the application's `bin` or the GAC, and so must the types
  of what is in it: the items of a collection, or what a field holds, even a field that the application's older build of
  a shared type doesn't have. A type of the host's own assembly loads only if the application's `bin` has that assembly
  too.
- **On a .NET Framework host,** that is any serializable type that the application can load: an enum, an array, a
  collection, a `[Serializable]` type of a library they share.
- **On a .NET 10 host,** BinaryFormatter is gone from .NET, and the host turns it back on. It references Microsoft's
  `System.Runtime.Serialization.Formatters` package, which Microsoft doesn't support, and sets the switch:

  ```xml
  <ItemGroup>
    <PackageReference Include="System.Runtime.Serialization.Formatters" Version="10.0.*" />
  </ItemGroup>
  <PropertyGroup>
    <EnableUnsafeBinaryFormatterSerialization>true</EnableUnsafeBinaryFormatterSerialization>
  </PropertyGroup>
  ```

  The switch is the whole process's: it turns BinaryFormatter on for everything else in the host too. The library never
  sets it. Even then, .NET Framework must find the type by the assembly name that .NET 10 writes:
  - **a type of .NET's core library,** such as an array, `List<T>`, `Dictionary<TKey, TValue>`, `Hashtable`, `Version`
    or an enum such as `DayOfWeek`, goes with no assembly name or, like the `TimeSpan` of a `List<TimeSpan>`, with that
    of .NET 10's own core library. Either way it is looked for in .NET Framework's, `mscorlib`, which has all of these;
  - **a type of another framework assembly** goes with the name of the .NET Framework assembly it came from, where .NET
    10 records one, as it does for `HashSet<T>` (`System.Core`) and `Uri` (`System`), and otherwise with that of .NET
    10's own, which .NET Framework has too for `HttpStatusCode` (`System.Net.Primitives`), say, but not for `UriKind`
    (`System.Private.Uri`);
  - **a `Dictionary` or `HashSet` whose key is a `Uri`,** an `IntPtr`, a `UIntPtr`, or a structure of `System.Drawing`
    such as `Point` or of `System.Data.SqlTypes` such as `SqlInt32`, doesn't load, though its parts would: its comparer
    goes with it, and .NET Framework can't make the one that .NET 10 uses for such a key. A list of them loads, and so
    does a `Dictionary` with the key's text as its key;
  - **a type from a library that the application also has** needs that library built for `netstandard2.0`, or for
    `net48` and `net10.0` under one name.

  A type from a `net10.0` assembly never loads in .NET Framework. Without the package and the switch, a value that needs
  BinaryFormatter fails, with a message that says what to add: a request value its request, in the middleware, and an
  application value the mapping.

The stream that BinaryFormatter reads here is one that the host's own BinaryFormatter wrote, from the host's own
objects, in the same process. BinaryFormatter's danger is a stream from someone else, which doesn't arise: a value built
from a request's data carries that data in its fields, not in the stream's types. A simple kind costs a copy, and one
that goes through BinaryFormatter costs serializing and deserializing it: a request value on each request, an
application value as each AppDomain is created.

## When a value can't cross

A request value:

| What | When | What happens |
| --- | --- | --- |
| An empty name, or a name without a function | at the mapping | `ArgumentException`, out of the mapping |
| A function that throws | each request, in the middleware | its exception comes out of the middleware, before anything of the request crosses |
| A value that BinaryFormatter can't serialize | same | `InvalidOperationException`: `The request value "{name}" for the classic ASP.NET application at {VirtualPath} can't cross into ASP.NET's AppDomain: BinaryFormatter can't serialize its {type}.`, with BinaryFormatter's exception inside |
| A value that needs BinaryFormatter, on a .NET 10 host that hasn't turned it on | same | `InvalidOperationException`: `The request value "{name}" for the classic ASP.NET application at {VirtualPath} is a {type}, which crosses into ASP.NET's AppDomain only through BinaryFormatter. .NET 10 runs BinaryFormatter only in an application that references the System.Runtime.Serialization.Formatters package and sets EnableUnsafeBinaryFormatterSerialization.` |
| A value whose type, or that of something in it, the application's AppDomain can't load, or whose deserialization throws | each request, in the AppDomain | 500, with no body, before any of the application's code for the request runs. The log has the Error `Processing the request to {path} in ASP.NET AppDomain {id} (host {token}) failed.`, from the .NET Framework side, with `The request value "{name}" couldn't be deserialized in ASP.NET's AppDomain: {reason}` |

What comes out of the middleware is the host's to handle, as for any middleware that throws: ASP.NET Core answers 500,
or the host's exception handler does, and logs it. A host that wants a request without the value to go on returns
`null` instead.

An application value:

| What | When | What happens |
| --- | --- | --- |
| An empty name, one that ASP.NET or the .NET Framework keeps an AppDomain's own data or settings under, or one that begins with `.`, since those are kept for ASP.NET's own | at the mapping | `ArgumentException`, out of the mapping |
| A value that BinaryFormatter can't serialize | same | `ArgumentException`: `The application value "{name}" for the classic ASP.NET application at {VirtualPath} can't cross into ASP.NET's AppDomain: BinaryFormatter can't serialize its {type}.`, with BinaryFormatter's exception inside |
| A value that needs BinaryFormatter, on a .NET 10 host that hasn't turned it on | same | `ArgumentException`: `The application value "{name}" for the classic ASP.NET application at {VirtualPath} is a {type}, which crosses into ASP.NET's AppDomain only through BinaryFormatter. .NET 10 runs BinaryFormatter only in an application that references the System.Runtime.Serialization.Formatters package and sets EnableUnsafeBinaryFormatterSerialization.` |
| A value whose type, or that of something in it, the application's AppDomain can't load, or whose deserialization throws | as each AppDomain is created | the AppDomain isn't created, and nothing of the application's after its start-up code runs in it. The log has the .NET Framework side's Error `Creating the ASP.NET AppDomain for {vp} at {pp} failed.`, with `The application value "{name}" couldn't be deserialized in ASP.NET's AppDomain: {reason}` |
| A name that the application's start-up code has given data of its own | same | the same, with `The application value "{name}" can't be given: the AppDomain has data of that name already, which the application's start-up code may have set.` |

An AppDomain that isn't created fails as any other does: the host's start, with `StartImmediately`; later, the request
that tried gets 500 and the others 503 for 5 seconds; and under `Overlapped`, a recycle that fails leaves the old copy
serving. See [a broken application after start](starting-and-stopping.md#a-broken-application-after-start).

An application that ASP.NET could not initialize gets no values, of either kind, so none can fail as above. Its
`web.config` doesn't parse, say, or its `App_Code` doesn't compile. ASP.NET then answers its requests with that error
itself, and that error is what the log has. A value could only hide it: with a `web.config` that doesn't parse, for
example, no type loads from the application's `bin`.

Nor does a value that couldn't be deserialized keep an [`App_Offline.htm`](recycling.md#app_offlinehtm-in-each-mode)
from being served. Partway through a deployment, the library that has its type may be gone from `bin`, with the file
there meanwhile. The AppDomain is then created without the values, so the host starts too, and ASP.NET answers every
request with the file's content and 503. The log has no error.

That goes for an AppDomain whose first request comes with the file there. One that has had its first request runs the
application until ASP.NET unloads it, and a request value that fails there still fails its request: the application
never runs without a value that the host gave it.
