# Values from the host

A page runs in the application's AppDomain, and sees nothing of the host's request but what the request itself carries:
its URL, headers and body, and the Windows account or client certificate that signed it in. What else the host knows
about a request, such as the user that its own authentication signed in, the tenant or the request's ID, it can give the
application as request values, which a page finds in its request's `HttpContext.Items`.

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
  as no AppDomain is ready, has run them.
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
rather than a request's doesn't belong there.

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
| `DateTime` | the same ticks and `Kind` |
| `DateTimeOffset` | the same clock time and offset |
| `TimeSpan`, `Guid` | the same value |
| `byte[]` | a copy |

A value matches by its exact type: an enum, or an array of another kind, is not one of them.

**Anything else** crosses through BinaryFormatter: the host serializes it, and the application's AppDomain deserializes
it, for each request.

- **Its type must load in the application's AppDomain,** from the application's `bin` or the GAC. A type of the host's
  own assembly loads only if the application's `bin` has that assembly too.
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
    or an enum such as `DayOfWeek`, goes with no assembly name, and .NET Framework looks for it in its own core library,
    `mscorlib`, which has all of these;
  - **a type of another framework assembly** goes with the name of the .NET Framework assembly it came from, where .NET
    10 records one, as it does for `HashSet<T>` (`System.Core`) and `Uri` (`System`);
  - **a type from a library that the application also has** needs that library built for `netstandard2.0`, or for
    `net48` and `net10.0` under one name.

  A type from a `net10.0` assembly never loads in .NET Framework. Without the package and the switch, a value that needs
  BinaryFormatter fails its request in the middleware, with a message that says what to add.

The stream that BinaryFormatter reads here is one that the host's own BinaryFormatter wrote, from the host's own
objects, in the same process. BinaryFormatter's danger is a stream from someone else, which doesn't arise: a value built
from a request's data carries that data in its fields, not in the stream's types. A simple kind costs a copy, and one
that goes through BinaryFormatter costs serializing and deserializing it, on each request.

## When a value can't cross

| What | When | What happens |
| --- | --- | --- |
| An empty name, or a name without a function | at the mapping | `ArgumentException`, out of the mapping |
| A function that throws | each request, in the middleware | its exception comes out of the middleware, before anything of the request crosses |
| A value that BinaryFormatter can't serialize | same | `InvalidOperationException`: `The request value "{name}" for the classic ASP.NET application at {VirtualPath} can't cross into ASP.NET's AppDomain: BinaryFormatter can't serialize its {type}.`, with BinaryFormatter's exception inside |
| A value that needs BinaryFormatter, on a .NET 10 host that hasn't turned it on | same | `InvalidOperationException`: `The request value "{name}" for the classic ASP.NET application at {VirtualPath} is a {type}, which crosses into ASP.NET's AppDomain only through BinaryFormatter. .NET 10 runs BinaryFormatter only in an application that references the System.Runtime.Serialization.Formatters package and sets EnableUnsafeBinaryFormatterSerialization.` |
| A value whose type the application's AppDomain can't load, or whose deserialization throws | each request, in the AppDomain | 500, with no body, before any of the application's code for the request runs. The log has the Error `Processing the request to {path} in ASP.NET AppDomain {id} (host {token}) failed.`, from the .NET Framework side, with `The request value "{name}" couldn't be deserialized in ASP.NET's AppDomain: {reason}` |

What comes out of the middleware is the host's to handle, as for any middleware that throws: ASP.NET Core answers 500,
or the host's exception handler does, and logs it. A host that wants a request without the value to go on returns
`null` instead.
