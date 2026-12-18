using System;
using System.Collections.Generic;
using System.Configuration;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Xml;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// What an AppDomain is made with and <c>web.config</c> says, for an application integrated into its host, whose
/// AppDomain exists already. ASP.NET reads it through its own configuration before it makes an AppDomain; here nothing may
/// touch that configuration before the AppDomain is set up, so the file is read as XML: the application's own, and what
/// its <c>configSource</c> and <c>file</c> attributes name.
/// </summary>
sealed class SiteConfiguration
{

    const string SwitchPrefix = "AppContext.SetSwitch:";

    readonly string folder;
    readonly XmlDocument? document;

    /// <summary>
    /// Reads the <c>web.config</c> in <paramref name="folder"/>. One that is missing says nothing, and neither does one
    /// that can't be read, which ASP.NET then reports itself as it initializes the application.
    /// </summary>
    public SiteConfiguration(string folder)
    {
        this.folder = folder;
        document = Load(Path.Combine(folder, "web.config"));

        try
        {
            var runtime = Sections("system.web", "httpRuntime").LastOrDefault();
            TargetFramework = ReadTargetFramework(runtime);
            if (TimeSpan.TryParse(runtime?.GetAttribute("defaultRegexMatchTimeout"), out var timeout) && timeout > TimeSpan.Zero)
                DefaultRegexMatchTimeout = timeout;

            CheckSupported();
        }
        catch (ConfigurationErrorsException e)
        {
            Error = e;
        }

        foreach (var setting in AppSettings())
        {
            if (!bool.TryParse(setting.Value, out var value))
                continue;

            if (setting.Key.StartsWith(SwitchPrefix, StringComparison.OrdinalIgnoreCase))
                Switches[setting.Key.Substring(SwitchPrefix.Length)] = value;
            else if (string.Equals(setting.Key, "aspnet:UseTaskFriendlySynchronizationContext", StringComparison.OrdinalIgnoreCase))
                UseTaskFriendlySynchronizationContext = value;
        }
    }

    /// <summary>
    /// What <c>web.config</c> asks for that the host's AppDomain can't give it, or has wrong, if anything: ASP.NET is
    /// handed it to fail the application with, as it does with an error of its own.
    /// </summary>
    public ConfigurationErrorsException? Error { get; private set; }

    /// <summary>
    /// The .NET Framework version ASP.NET behaves as: <c>httpRuntime</c>'s <c>targetFramework</c>. <c>null</c> without
    /// one, when ASP.NET behaves as 4.0.
    /// </summary>
    public FrameworkName? TargetFramework { get; }

    /// <summary>
    /// <c>httpRuntime</c>'s <c>defaultRegexMatchTimeout</c>, if set.
    /// </summary>
    public TimeSpan? DefaultRegexMatchTimeout { get; }

    /// <summary>
    /// The <c>AppContext</c> switches <c>appSettings</c> sets, each with a key of <c>AppContext.SetSwitch:</c> and the
    /// switch's name.
    /// </summary>
    public IDictionary<string, bool> Switches { get; } = new Dictionary<string, bool>();

    /// <summary>
    /// Whether ASP.NET's synchronization context is the one <c>await</c> needs: the setting
    /// <c>aspnet:UseTaskFriendlySynchronizationContext</c>, and without it, from 4.5 on.
    /// </summary>
    public bool UseTaskFriendlySynchronizationContext { get; private set; }

    FrameworkName? ReadTargetFramework(XmlElement? runtime)
    {
        var value = runtime?.GetAttribute("targetFramework");
        if (string.IsNullOrEmpty(value))
            return null;

        if (!Version.TryParse(value, out var version))
            throw new ConfigurationErrorsException($"The targetFramework of httpRuntime, '{value}', is not a version.", runtime);

        UseTaskFriendlySynchronizationContext = version >= new Version(4, 5);
        return new FrameworkName(".NETFramework", version);
    }

    /// <summary>
    /// Throws for what only an AppDomain made for the application can give it.
    /// </summary>
    void CheckSupported()
    {
        foreach (var trust in Sections("system.web", "trust"))
        {
            var level = trust.GetAttribute("level");
            if (level.Length > 0 && level != "Full")
                throw new ConfigurationErrorsException($"The application asks for {level} trust, and the host runs in full trust. Map it with MapSystemWeb, which gives it an AppDomain of its own.", trust);
            if (string.Equals(trust.GetAttribute("legacyCasModel"), "true", StringComparison.OrdinalIgnoreCase))
                throw new ConfigurationErrorsException("The application asks for the legacy CAS model, which the host doesn't have. Map it with MapSystemWeb, which gives it an AppDomain of its own.", trust);
        }

        foreach (var cache in Sections("system.web", "caching", "cache"))
        {
            var provider = cache.GetAttribute("defaultProvider");
            if (provider.Length > 0 && provider != "AspNetCache")
                throw new ConfigurationErrorsException($"The application asks for the cache provider {provider}, which ASP.NET takes only for an AppDomain it creates. Map it with MapSystemWeb, which gives it one.", cache);
        }
    }

    IEnumerable<KeyValuePair<string, string>> AppSettings()
    {
        foreach (var section in Sections("appSettings"))
        {
            foreach (var add in Elements(section, "add"))
                yield return new KeyValuePair<string, string>(add.GetAttribute("key"), add.GetAttribute("value"));

            // which adds to, and wins over, what the section itself has
            var file = section.GetAttribute("file");
            if (file.Length > 0)
                foreach (var add in Elements(Load(Path.Combine(folder, file)), "appSettings", "add"))
                    yield return new KeyValuePair<string, string>(add.GetAttribute("key"), add.GetAttribute("value"));
        }
    }

    /// <summary>
    /// A section, wherever <c>web.config</c> has it for the whole application: on its own, or in a <c>location</c> for
    /// the application's own path; and from the file its <c>configSource</c> names, if it does.
    /// </summary>
    IEnumerable<XmlElement> Sections(params string[] path)
    {
        var locations = Elements(document, "configuration", "location").Where(l => l.GetAttribute("path") is "" or ".");
        foreach (var section in Elements(document, "configuration").Concat(locations).SelectMany(parent => Elements(parent, path)))
        {
            var source = section.GetAttribute("configSource");
            if (source.Length == 0)
                yield return section;
            else if (Load(Path.Combine(folder, source))?.DocumentElement is { } root)
                yield return root;
        }
    }

    /// <summary>
    /// The elements at a path of local names below a node: <c>assemblyBinding</c> has a namespace of its own, and some
    /// files give <c>configuration</c> one.
    /// </summary>
    static IEnumerable<XmlElement> Elements(XmlNode? parent, params string[] path)
    {
        IEnumerable<XmlNode> nodes = parent == null ? Array.Empty<XmlNode>() : new[] { parent };
        foreach (var name in path)
            nodes = nodes.SelectMany(n => n.ChildNodes.OfType<XmlElement>()).Where(e => e.LocalName == name);

        return nodes.OfType<XmlElement>();
    }

    static XmlDocument? Load(string file)
    {
        try
        {
            if (!File.Exists(file))
                return null;

            using (var reader = XmlReader.Create(file))
            {
                var document = new XmlDocument() { XmlResolver = null };
                document.Load(reader);
                return document;
            }
        }
        catch (Exception e) when (e is XmlException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // ASP.NET reads the same file next, and says what is wrong with it
            return null;
        }
    }

}
