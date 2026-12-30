using System.Runtime.InteropServices;

namespace Tapal.Platform;

internal readonly record struct LinuxSecretServiceMetadata(int MatchingItems, int LockedItems);

internal static partial class LinuxSecretServiceMetadataLookup
{
    private const string LibSecret = "libsecret-1.so.0";
    private const string LibGlib = "libglib-2.0.so.0";
    private const string LibGObject = "libgobject-2.0.so.0";
    private const string LibGio = "libgio-2.0.so.0";
    // libsecret's ALL flag is bit 1. Do not request UNLOCK or LOAD_SECRETS.
    private const uint SearchAll = 1 << 1;

    internal static Task<LinuxSecretServiceMetadata> ReadAsync(
        string service, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(name);
        if (service.Contains('\0') || name.Contains('\0'))
        {
            throw new ArgumentException("Secret metadata attributes must not contain NUL characters.");
        }

        // Await the actual native call, including its cleanup, rather than abandoning
        // it on cancellation while its borrowed buffers or creation lease are released.
        return Task.Run(() => ReadCore(service, name, cancellationToken), cancellationToken);
    }

    private static LinuxSecretServiceMetadata ReadCore(string service, string name, CancellationToken cancellationToken)
    {
        IntPtr glib = IntPtr.Zero, gobject = IntPtr.Zero, attributes = IntPtr.Zero;
        IntPtr cancellable = IntPtr.Zero, nativeService = IntPtr.Zero, items = IntPtr.Zero, error = IntPtr.Zero;
        IntPtr unrefItem = IntPtr.Zero;
        var buffers = new List<IntPtr>();
        CancellationTokenRegistration registration = default;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            glib = NativeLibrary.Load(LibGlib);
            gobject = NativeLibrary.Load(LibGObject);
            unrefItem = NativeLibrary.GetExport(gobject, "g_object_unref");
            attributes = g_hash_table_new(
                NativeLibrary.GetExport(glib, "g_str_hash"),
                NativeLibrary.GetExport(glib, "g_str_equal"));
            if (attributes == IntPtr.Zero)
            {
                throw new InvalidOperationException("Could not allocate Linux secret metadata attributes.");
            }

            AddAttribute("service", service);
            AddAttribute("account", name);
            cancellable = g_cancellable_new();
            if (cancellable == IntPtr.Zero)
            {
                throw new InvalidOperationException("Could not allocate Linux secret metadata cancellation.");
            }
            var ownedCancellable = cancellable;
            registration = cancellationToken.Register(() => g_cancellable_cancel(ownedCancellable));
            nativeService = secret_service_get_sync(0, cancellable, out error);
            ThrowIfFailed(error, cancellationToken);
            if (nativeService == IntPtr.Zero)
            {
                throw new InvalidOperationException("Linux Secret Service metadata is unavailable.");
            }

            items = secret_service_search_sync(nativeService, IntPtr.Zero, attributes, SearchAll, cancellable, out error);
            ThrowIfFailed(error, cancellationToken);
            var matching = 0;
            var locked = 0;
            for (var node = items; node != IntPtr.Zero;)
            {
                var entry = Marshal.PtrToStructure<NativeList>(node);
                matching = checked(matching + 1);
                if (secret_item_get_locked(entry.Data) != 0)
                {
                    locked = checked(locked + 1);
                }
                node = entry.Next;
            }
            cancellationToken.ThrowIfCancellationRequested();
            return new LinuxSecretServiceMetadata(matching, locked);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException("Linux production secrets require libsecret metadata support.", exception);
        }
        finally
        {
            // Dispose waits for an in-flight cancellation callback before freeing
            // its native pointer. Native search has already returned at this point.
            registration.Dispose();
            if (items != IntPtr.Zero) g_list_free_full(items, unrefItem);
            if (error != IntPtr.Zero) g_error_free(error);
            if (nativeService != IntPtr.Zero) g_object_unref(nativeService);
            if (cancellable != IntPtr.Zero) g_object_unref(cancellable);
            if (attributes != IntPtr.Zero) g_hash_table_unref(attributes);
            foreach (var buffer in buffers) Marshal.FreeCoTaskMem(buffer);
            if (gobject != IntPtr.Zero) NativeLibrary.Free(gobject);
            if (glib != IntPtr.Zero) NativeLibrary.Free(glib);
        }

        void AddAttribute(string key, string value)
        {
            var nativeKey = Marshal.StringToCoTaskMemUTF8(key);
            buffers.Add(nativeKey);
            var nativeValue = Marshal.StringToCoTaskMemUTF8(value);
            buffers.Add(nativeValue);
            // No key/value destructors: the table borrows these owned UTF-8 buffers.
            g_hash_table_insert(attributes, nativeKey, nativeValue);
        }
    }

    private static void ThrowIfFailed(IntPtr error, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (error != IntPtr.Zero)
        {
            var code = Marshal.PtrToStructure<NativeError>(error).Code;
            // Native messages may contain identity data; report only the numeric code.
            throw new InvalidOperationException($"Could not inspect Linux Secret Service metadata. Native code: {code}.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeList
    {
        internal IntPtr Data;
        internal IntPtr Next;
        internal IntPtr Previous;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeError
    {
        internal uint Domain;
        internal int Code;
        internal IntPtr Message;
    }

    [DllImport(LibSecret, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr secret_service_get_sync(uint flags, IntPtr cancellable, out IntPtr error);
    [DllImport(LibSecret, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr secret_service_search_sync(IntPtr service, IntPtr schema, IntPtr attributes, uint flags, IntPtr cancellable, out IntPtr error);
    [DllImport(LibSecret, CallingConvention = CallingConvention.Cdecl)]
    private static extern int secret_item_get_locked(IntPtr item);
    [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr g_hash_table_new(IntPtr hash, IntPtr equal);
    [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
    private static extern int g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);
    [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void g_hash_table_unref(IntPtr table);
    [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void g_list_free_full(IntPtr list, IntPtr freeItem);
    [DllImport(LibGlib, CallingConvention = CallingConvention.Cdecl)]
    private static extern void g_error_free(IntPtr error);
    [DllImport(LibGObject, CallingConvention = CallingConvention.Cdecl)]
    private static extern void g_object_unref(IntPtr instance);
    [DllImport(LibGio, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr g_cancellable_new();
    [DllImport(LibGio, CallingConvention = CallingConvention.Cdecl)]
    private static extern void g_cancellable_cancel(IntPtr cancellable);
}
