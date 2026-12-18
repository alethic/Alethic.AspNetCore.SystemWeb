using System;
using System.Collections;
using System.Collections.Generic;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// The features behind an <see cref="HttpContext"/>, which counts how often the context is used: whatever is asked of one
/// asks this first. Two threads that do at once may each clear what the other has just found.
/// </summary>
sealed class CountedFeatures : IFeatureCollection
{

    readonly FeatureCollection features = new FeatureCollection();

    /// <summary>
    /// Creates a context over these features, for a request with none of its own yet.
    /// </summary>
    public HttpContext CreateContext()
    {
        Set<IHttpRequestFeature>(new HttpRequestFeature());
        Set<IHttpResponseFeature>(new HttpResponseFeature());
        return new DefaultHttpContext(this);
    }

    /// <summary>
    /// How often the context has been used.
    /// </summary>
    public int Uses { get; private set; }

    IFeatureCollection Used()
    {
        Uses++;
        return features;
    }

    public object? this[Type key] { get => Used()[key]; set => Used()[key] = value; }

    public bool IsReadOnly => Used().IsReadOnly;

    public int Revision => Used().Revision;

    public TFeature? Get<TFeature>() => Used().Get<TFeature>();

    public void Set<TFeature>(TFeature? instance) => Used().Set(instance);

    public IEnumerator<KeyValuePair<Type, object>> GetEnumerator() => Used().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

}
