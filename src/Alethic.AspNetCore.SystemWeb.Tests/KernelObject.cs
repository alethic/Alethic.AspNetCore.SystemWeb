using System.Runtime.InteropServices;

using Xunit;

namespace Alethic.AspNetCore.SystemWeb.Tests;

/// <summary>
/// What Windows knows of one of its objects, an event say.
/// </summary>
static class KernelObject
{

    [DllImport("ntdll.dll", ExactSpelling = true)]
    static extern int NtQueryObject(SafeHandle handle, int informationClass, [Out] int[] information, int length, out int returned);

    /// <summary>
    /// How many handles there are to the object that <paramref name="handle"/> is for, this one included.
    /// </summary>
    public static int CountHandles(SafeHandle handle)
    {
        // ObjectBasicInformation: attributes, access, how many handles, and what is of no interest here
        var information = new int[14];
        Assert.Equal(0, NtQueryObject(handle, 0, information, information.Length * sizeof(int), out _));
        return information[2];
    }

}
