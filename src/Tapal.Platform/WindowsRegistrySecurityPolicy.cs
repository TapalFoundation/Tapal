using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Tapal.Platform;

/// <summary>
/// Conservative descriptor admission for an already established registry ownership domain.
/// This does not perform an access check, resolve group membership, or establish a filesystem root.
/// The caller must separately verify that ancestors are directories and retain their identities.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsRegistrySecurityPolicy
{
    private const string Rejected = "The Windows registry ownership security policy is unavailable.";

    // File/directory specific rights, standard rights, ACCESS_SYSTEM_SECURITY and generic rights.
    // MAXIMUM_ALLOWED is an access request, not an admitted grant in this descriptor policy.
    private const uint KnownAccessMask = 0xF11F01FF;

    // LIST_DIRECTORY, ADD_FILE, ADD_SUBDIRECTORY, READ_EA, TRAVERSE, READ_ATTRIBUTES,
    // READ_CONTROL, SYNCHRONIZE, GENERIC_READ and GENERIC_EXECUTE. Explicit creation rights
    // do not authorize replacing the existing protected child. Broad GENERIC_WRITE is refused
    // rather than assuming a directory generic mapping; EA/attribute writes are also excluded.
    private const uint UntrustedAncestorAccessMask = 0xA01200AF;

    private const AceFlags SupportedAceFlags = AceFlags.ObjectInherit | AceFlags.ContainerInherit |
        AceFlags.NoPropagateInherit | AceFlags.InheritOnly | AceFlags.Inherited;

    internal static void Validate(RawSecurityDescriptor descriptor, string currentUserSid, bool privateNode)
    {
        var currentUser = EncodeCanonicalSid(currentUserSid);
        var system = EncodeCanonicalSid("S-1-5-18");
        var administrators = EncodeCanonicalSid("S-1-5-32-544");
        var trustedInstaller = EncodeCanonicalSid(
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

        if (descriptor is null || descriptor.Owner is null ||
            (descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 ||
            descriptor.DiscretionaryAcl is not { } acl ||
            (acl.Revision != 2 && acl.Revision != 4))
        {
            throw Reject();
        }

        bool IsTrusted(byte[] sid) => sid.AsSpan().SequenceEqual(currentUser) ||
            sid.AsSpan().SequenceEqual(system) || sid.AsSpan().SequenceEqual(administrators) ||
            sid.AsSpan().SequenceEqual(trustedInstaller);

        var owner = CopySid(descriptor.Owner);
        if (privateNode)
        {
            if (!owner.AsSpan().SequenceEqual(currentUser) ||
                (descriptor.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
            {
                throw Reject();
            }
        }
        else if (!IsTrusted(owner))
        {
            throw Reject();
        }

        foreach (GenericAce entry in acl)
        {
            // Reject unknown, object, conditional/callback and audit ACEs even when inherit-only.
            // No unsupported ACE is treated as harmless because a preceding deny appears to win.
            if (entry is not CommonAce ace || ace.IsCallback || ace.OpaqueLength != 0 ||
                (ace.AceType != AceType.AccessAllowed && ace.AceType != AceType.AccessDenied) ||
                (ace.AceQualifier != AceQualifier.AccessAllowed && ace.AceQualifier != AceQualifier.AccessDenied) ||
                (ace.AceFlags & ~SupportedAceFlags) != 0)
            {
                throw Reject();
            }

            var mask = unchecked((uint)ace.AccessMask);
            var sid = CopySid(ace.SecurityIdentifier);
            if ((mask & ~KnownAccessMask) != 0 ||
                ((ace.AceFlags & (AceFlags.InheritOnly | AceFlags.NoPropagateInherit)) != 0 &&
                 (ace.AceFlags & (AceFlags.ObjectInherit | AceFlags.ContainerInherit)) == 0))
            {
                throw Reject();
            }

            // Inherit-only entries do not grant access to this node. Every retained child is
            // inspected separately; private children additionally require a protected DACL.
            if ((ace.AceFlags & AceFlags.InheritOnly) != 0 || ace.AceQualifier == AceQualifier.AccessDenied)
            {
                continue;
            }

            if (!IsTrusted(sid) && (privateNode || (mask & ~UntrustedAncestorAccessMask) != 0))
            {
                throw Reject();
            }
        }
    }

    private static byte[] CopySid(SecurityIdentifier sid)
    {
        if (sid is null)
        {
            throw Reject();
        }

        // Copying the existing binary representation performs no account lookup or SID conversion.
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        if (bytes.Length < 12 || bytes[0] != 1 || bytes[1] is < 1 or > 15 ||
            bytes.Length != 8 + (4 * bytes[1]))
        {
            throw Reject();
        }

        return bytes;
    }

    private static byte[] EncodeCanonicalSid(string text)
    {
        // The adapter supplies the OS current-user SID in canonical decimal form. Parse it here
        // without SecurityIdentifier(string), Value, translation, token access or other OS calls.
        if (string.IsNullOrEmpty(text) || text.Length > 184)
        {
            throw Reject();
        }

        var parts = text.Split('-');
        if (parts.Length is < 4 or > 18 || parts[0] != "S" || parts[1] != "1" ||
            !TryCanonicalUnsigned(parts[2], out var authority) || authority > 0xFFFFFFFFFFFFUL)
        {
            throw Reject();
        }

        var bytes = new byte[8 + ((parts.Length - 3) * 4)];
        bytes[0] = 1;
        bytes[1] = (byte)(parts.Length - 3);
        for (var index = 7; index >= 2; index--)
        {
            bytes[index] = (byte)authority;
            authority >>= 8;
        }

        for (var index = 3; index < parts.Length; index++)
        {
            if (!TryCanonicalUnsigned(parts[index], out var subAuthority) || subAuthority > uint.MaxValue)
            {
                throw Reject();
            }

            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8 + ((index - 3) * 4), 4), (uint)subAuthority);
        }

        return bytes;
    }

    private static bool TryCanonicalUnsigned(string text, out ulong value)
    {
        value = 0;
        return text.Length > 0 && (text.Length == 1 || text[0] != '0') &&
            ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }

    private static InvalidOperationException Reject() => new(Rejected);
}
