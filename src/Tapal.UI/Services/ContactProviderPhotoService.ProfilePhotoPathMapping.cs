using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Tapal.Core.Contracts;
using Tapal.Data.Store;

namespace Tapal.App.Services;

public sealed partial class ContactProviderPhotoService
{
    // A lexical view of this already configured service/read, never a caller
    // root, source file factory or census completeness/physical-close grant.
    internal IProfilePhotoSourcePathMapping ReserveProfilePhotoRootMapping(ProfileMutationReadLease actualRead)
    {
        PhotoSource actual; lock (profilePhotoGate) actual = profilePhotoSource ?? throw PhotoHeld();
        return actual.ReservePathMapping(actualRead);
    }
    private sealed partial class PhotoSource
    {
        private string RetainedConfiguredPathRoot => root;
        internal IProfilePhotoSourcePathMapping ReservePathMapping(ProfileMutationReadLease actualRead)
        {
            actualRead.RequireCurrentOwnership(participant, owner);
            var child = new SourcePathMapping(this, actualRead);
            Retain(child);
            actualRead.RetainPhysicalOwner(child); // Before exposure to any SQL producer.
            return child;
        }
        // This first increment covers the canonical absolute current published
        // path. Relative/file-URI and unqualified source forms remain pending.
        // Source0 scalar bytes are copied unchanged by Data, never rewritten.
        private sealed class SourcePathMapping : IProfilePhotoSourcePathMapping, IPhotoPhysicalChild
        {
            private readonly object mappingGate = new();
            private PhotoSource? source;
            private ProfileMutationReadLease? read;
            private Task? close;
            internal SourcePathMapping(PhotoSource source, ProfileMutationReadLease read)
            { this.source = source; this.read = read; RequireCanonicalRoot(source.RetainedConfiguredPathRoot); }
            public void RequireRetainedSource()
            {
                lock (mappingGate) Require();
            }
            private PhotoSource Require()
            {
                var actual = source ?? throw PhotoHeld();
                if (close is not null || read is null) throw PhotoHeld();
                read.RequireCurrentOwnership(actual.ActualParticipant, actual.ActualOwner);
                return actual;
            }
            public int MeasureNativeComponents(ReadOnlySpan<byte> actualRawScalar,
                ProfileLogicalSqlTextEncoding actualEncoding)
            {
                lock (mappingGate)
                {
                    var actual = Require();
                    return Parse(actual.RetainedConfiguredPathRoot, actualRawScalar, actualEncoding, default, write: false);
                }
            }
            public void WriteNativeComponents(ReadOnlySpan<byte> actualRawScalar,
                ProfileLogicalSqlTextEncoding actualEncoding, Span<byte> admittedDestination)
            {
                lock (mappingGate)
                {
                    var actual = Require();
                    var expected = Parse(actual.RetainedConfiguredPathRoot, actualRawScalar, actualEncoding, default, write: false);
                    if (expected == 0 || admittedDestination.Length != expected) throw PhotoHeld();
                    if (Parse(actual.RetainedConfiguredPathRoot, actualRawScalar, actualEncoding, admittedDestination, write: true) != expected)
                        throw PhotoHeld();
                }
            }
            private static int Parse(string retainedRoot, ReadOnlySpan<byte> raw,
                ProfileLogicalSqlTextEncoding encoding, Span<byte> destination, bool write)
            {
                var scalar = new SourceScalar(raw, encoding); var prefix = retainedRoot.AsSpan();
                while (!prefix.IsEmpty)
                {
                    if (Rune.DecodeFromUtf16(prefix, out var expected, out var consumed) != OperationStatus.Done) throw PhotoHeld();
                    var next = scalar.Next();
                    if (next < 0 || (OperatingSystem.IsWindows() ? Rune.ToUpperInvariant(new Rune(next)) != Rune.ToUpperInvariant(expected) : next != expected.Value))
                        return 0;
                    prefix = prefix[consumed..];
                }
                if (scalar.Next() != Path.DirectorySeparatorChar) return 0;
                // Published components are actual lower-hex account/hash IDs
                // and generation IDs, followed by the service's five formats.
                if (write)
                {
                    BinaryPrimitives.WriteUInt16LittleEndian(destination, 2);
                    BinaryPrimitives.WriteUInt32LittleEndian(destination[2..], 64);
                }
                for (var index = 0; index < 64; index++)
                {
                    var next = scalar.Next(); if (!LowerHex(next)) return 0;
                    if (write) destination[6 + index] = (byte)next;
                }
                if (scalar.Next() != Path.DirectorySeparatorChar) return 0;
                const int fileAt = 74;
                for (var index = 0; index < 98; index++)
                {
                    var next = scalar.Next();
                    if (index is 64 or 97 ? next != '.' : !LowerHex(next)) return 0;
                    if (write) destination[fileAt + index] = (byte)next;
                }
                var a = scalar.Next(); var b = scalar.Next(); var c = scalar.Next(); var d = scalar.Next();
                var length = d < 0 ? 3 : 4;
                if (!(length == 3 && (a == 'j' && b == 'p' && c == 'g' || a == 'p' && b == 'n' && c == 'g' ||
                        a == 'g' && b == 'i' && c == 'f' || a == 'b' && b == 'm' && c == 'p') ||
                      length == 4 && a == 'w' && b == 'e' && c == 'b' && d == 'p' && scalar.Next() < 0)) return 0;
                var fileLength = 98 + length; var total = checked(fileAt + fileLength);
                if (write)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(destination[70..], checked((uint)fileLength));
                    destination[fileAt + 98] = (byte)a; destination[fileAt + 99] = (byte)b; destination[fileAt + 100] = (byte)c;
                    if (length == 4) destination[fileAt + 101] = (byte)d;
                }
                return total;
            }
            private static bool LowerHex(int scalar) => scalar is >= '0' and <= '9' or >= 'a' and <= 'f';
            private static void RequireCanonicalRoot(string actual)
            {
                if (!Path.IsPathFullyQualified(actual) || actual.Length == 0 || actual[^1] == Path.DirectorySeparatorChar ||
                    actual.AsSpan().IndexOf('\0') >= 0 || OperatingSystem.IsWindows() && actual.AsSpan().IndexOf('/') >= 0) throw PhotoHeld();
                var start = 0;
                for (var at = 0; at <= actual.Length; at++)
                {
                    if (at < actual.Length && actual[at] != Path.DirectorySeparatorChar) continue;
                    var segment = actual.AsSpan(start, at - start);
                    if (segment.SequenceEqual(".") || segment.SequenceEqual("..") ||
                        segment.IsEmpty && at != 0 && !(OperatingSystem.IsWindows() && at == 1 && actual[0] == Path.DirectorySeparatorChar))
                        throw PhotoHeld();
                    start = at + 1;
                }
                var remaining = actual.AsSpan();
                while (!remaining.IsEmpty)
                {
                    if (Rune.DecodeFromUtf16(remaining, out _, out var consumed) != OperationStatus.Done) throw PhotoHeld();
                    remaining = remaining[consumed..];
                }
            }
            private ref struct SourceScalar(ReadOnlySpan<byte> input, ProfileLogicalSqlTextEncoding encoding)
            {
                private ReadOnlySpan<byte> remaining = input;
                internal int Next()
                {
                    if (remaining.IsEmpty) return -1;
                    if (encoding == ProfileLogicalSqlTextEncoding.Utf8)
                    {
                        if (Rune.DecodeFromUtf8(remaining, out var value, out var consumed) != OperationStatus.Done) throw PhotoHeld();
                        remaining = remaining[consumed..]; return value.Value;
                    }
                    if (encoding is not (ProfileLogicalSqlTextEncoding.Utf16LittleEndian or ProfileLogicalSqlTextEncoding.Utf16BigEndian) ||
                        remaining.Length < 2) throw PhotoHeld();
                    var first = Unit();
                    if (first is >= 0xdc00 and <= 0xdfff) throw PhotoHeld();
                    if (first is < 0xd800 or > 0xdbff) return first;
                    if (remaining.Length < 2) throw PhotoHeld(); var second = Unit();
                    if (second is < 0xdc00 or > 0xdfff) throw PhotoHeld();
                    return 0x10000 + ((first - 0xd800) << 10) + second - 0xdc00;
                }
                private ushort Unit()
                {
                    var value = encoding == ProfileLogicalSqlTextEncoding.Utf16LittleEndian ?
                        BinaryPrimitives.ReadUInt16LittleEndian(remaining) : BinaryPrimitives.ReadUInt16BigEndian(remaining);
                    remaining = remaining[2..]; return value;
                }
            }
            public void RequireNotCurrentProducer() { /* Pure synchronous view has no independent asynchronous producer. */ }
            public ValueTask DisposeAsync()
            {
                lock (mappingGate)
                {
                    if (close is not null) return new(close);
                    var actual = source; source = null; read = null;
                    actual?.Retire(this); close = Task.CompletedTask; return new(close);
                }
            }
        }
    }
}
