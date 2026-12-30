using SharedNative = Innvt.Framework.Platform.Desktop.Storage.Windows.WindowsStorageNative;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Tapal.Platform;

/// <summary>
/// One native component under a caller-owned retained parent. Does not select an
/// authority, validate token/ACL/identity, or interpret absence as permission to create.
/// The caller owns a returned handle and must inspect it before trusting the object.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsStorageRelativeOpen
{
    internal enum Outcome { Opened, Created, NameCollision, NameNotFound, Contended }
    internal readonly record struct Result(SafeFileHandle? Handle, Outcome Outcome);

    internal static Result Open(SafeFileHandle parent, string name, bool directory,
        bool exclusive, bool writable, byte[]? creationDescriptor,
        bool caseSensitive = false, bool metadataOnly = false)
    {
        var opened = SharedNative.Open(parent, name, directory, exclusive, writable,
            creationDescriptor, caseSensitive, metadataOnly);
        var outcome = opened.Outcome switch
        {
            SharedNative.Outcome.Opened => Outcome.Opened,
            SharedNative.Outcome.Created => Outcome.Created,
            SharedNative.Outcome.NameCollision => Outcome.NameCollision,
            SharedNative.Outcome.NameNotFound => Outcome.NameNotFound,
            SharedNative.Outcome.Contended => Outcome.Contended,
            _ => throw Unavailable()
        };
        return new(opened.Handle, outcome);
    }

    private static IOException Unavailable() =>
        new("The native Windows storage component could not be opened safely.");

}
