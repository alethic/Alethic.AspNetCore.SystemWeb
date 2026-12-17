using System.Collections;
using System.Reflection;
using System.Web.Hosting;

namespace Alethic.AspNetCore.SystemWeb.Shim.Hosting;

/// <summary>
/// The file changes ASP.NET has yet to act on, in place of its own queue of them. Once ASP.NET has decided to unload the
/// AppDomain there are none, and none are added.
/// </summary>
/// <remarks>
/// ASP.NET acts on changes one after the other, on one thread. On one that has it unload the AppDomain, that thread waits
/// for others to follow, if told to (<c>httpRuntime</c>'s <c>waitChangeNotification</c>), and then goes on with those that
/// did. An AppDomain that is to serve on would drop the pages among them, and compile the new ones for its old code.
/// </remarks>
sealed class ChangeQueue : Queue
{

    static readonly PropertyInfo shutdownInitiated = Internals.Property(typeof(HostingEnvironment), "ShutdownInitiated");

    readonly object syncRoot;

    ChangeQueue(Queue queue) :
        base(queue)
    {
        // what a thread that is at the old one holds
        syncRoot = queue.SyncRoot;
    }

    /// <summary>
    /// Puts one in place of ASP.NET's.
    /// </summary>
    public static void Install()
    {
        var field = Internals.Field(Internals.Type("System.Web.DirectoryMonitor"), "s_notificationQueue");
        var queue = (Queue)field.GetValue(null);
        lock (queue.SyncRoot)
            field.SetValue(null, new ChangeQueue(queue));
    }

    static bool IsClosed => (bool)shutdownInitiated.GetValue(null);

    public override object SyncRoot => syncRoot;

    public override int Count => IsClosed ? 0 : base.Count;

    public override void Enqueue(object item)
    {
        if (!IsClosed)
            base.Enqueue(item);
    }

}
