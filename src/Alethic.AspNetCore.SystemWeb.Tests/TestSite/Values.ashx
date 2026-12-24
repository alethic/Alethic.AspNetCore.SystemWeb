<%@ WebHandler Language="C#" Class="ValuesHandler" %>

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Web;

/// <summary>
/// Writes what the query string names: each of its <c>item</c>s from the request's <c>Items</c>, each of its <c>data</c>
/// from the AppDomain's data, and each of its <c>application</c>s from the application's state, as
/// <c>name: type: value</c>, or <c>name: none</c> for one that isn't there. A value is written so that a test can compare
/// it exactly: a float or a double by its bits, a DateTime by its ticks and kind, a collection item by item.
/// </summary>
public class ValuesHandler : IHttpHandler
{

    public bool IsReusable
    {
        get { return true; }
    }

    public void ProcessRequest(HttpContext context)
    {
        context.Response.ContentType = "text/plain";
        foreach (string name in context.Request.QueryString.GetValues("item") ?? new string[0])
            Write(context.Response, name, context.Items.Contains(name), context.Items[name]);
        foreach (string name in context.Request.QueryString.GetValues("data") ?? new string[0])
            Write(context.Response, name, AppDomain.CurrentDomain.GetData(name) != null, AppDomain.CurrentDomain.GetData(name));
        foreach (string name in context.Request.QueryString.GetValues("application") ?? new string[0])
            Write(context.Response, name, context.Application[name] != null, context.Application[name]);
    }

    static void Write(HttpResponse response, string name, bool there, object value)
    {
        response.Write(name + ": " + (there ? (value == null ? "null" : value.GetType() + ": " + Format(value)) : "none") + "\n");
    }

    static string Format(object value)
    {
        if (value is float)
            return BitConverter.ToInt32(BitConverter.GetBytes((float)value), 0).ToString("X8");
        if (value is double)
            return BitConverter.DoubleToInt64Bits((double)value).ToString("X16");
        if (value is DateTime)
            return Format((DateTime)value);
        if (value is DateTimeOffset)
            return ((DateTimeOffset)value).Ticks.ToString(CultureInfo.InvariantCulture) + " " + ((DateTimeOffset)value).Offset.TotalMinutes.ToString(CultureInfo.InvariantCulture);
        if (value is TimeSpan)
            return ((TimeSpan)value).Ticks.ToString(CultureInfo.InvariantCulture);
        if (value is char)
            return ((int)(char)value).ToString(CultureInfo.InvariantCulture);
        if (value is string)
            return "\"" + value + "\"";
        if (value.GetType() == typeof(byte[]))
            return BitConverter.ToString((byte[])value);
        if (value is IEnumerable)
        {
            List<string> items = new List<string>();
            foreach (object item in (IEnumerable)value)
                items.Add(Format(item));
            return "[" + string.Join(",", items) + "]";
        }

        IFormattable formattable = value as IFormattable;
        return formattable != null ? formattable.ToString(null, CultureInfo.InvariantCulture) : value.ToString();
    }

    /// <summary>
    /// A DateTime's ticks and kind; and for a local time in the hour that a fall back repeats, which pass through it, which
    /// they don't show.
    /// </summary>
    static string Format(DateTime time)
    {
        string written = time.Ticks.ToString(CultureInfo.InvariantCulture) + " " + time.Kind;
        if (time.Kind == DateTimeKind.Local && TimeZoneInfo.Local.IsAmbiguousTime(time))
            written += time.IsDaylightSavingTime() ? ", daylight saving time" : ", standard time";

        return written;
    }

}
