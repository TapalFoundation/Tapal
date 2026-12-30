// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Tapal contributors.
using System.Text.Json;
using Tapal.Core.Contracts;
using Tapal.Core.Domain;

namespace Tapal.Core.Contacts;

/// <summary>Ordinary local card content only; no provider or row lifetime authority.</summary>
public static class ContactRestoreProjection
{
    // Retained first-pass AND receiver destinations: JSON/model/list copies,
    // SerializeStrings ToArray plus worst-case JSON escaping/output buffers,
    // nine-field/extra-six binder arrays, exact SQL readback and inert map.
    // The original input admits this before any destination factory exists.
    public static long RequiredReceiverBytes(ProfileTransferSqlArchiveRow row)
    {
        long characters = 0;
        foreach (var field in row.Fields)
            characters = checked(characters + (field.Value.Text?.Length ?? 0));
        return checked(256L * 1024 + 64L * characters);
    }
    public static bool TryCapture(ProfileTransferSqlArchiveRow row, CancellationToken token, out Contact? captured)
    {
        captured = null; token.ThrowIfCancellationRequested();
        if (row.TableName != "contacts" || (row.SourceCatalog < 100 || !Tapal.Core.Domain.ProfileTransferSqlCarrierPolicy.IsSupportedSourceCatalog(row.SourceCatalog)) ||
            row.SourceRowId is null || row.Fields.Count != 15) return false;
        var policy = ProfileTransferSqlCarrierPolicy.SelectCapturedTable(
            ProfileTransferSqlCarrierPolicy.CaptureKnownTableId("contacts"), row.SourceCatalog).Policy;
        if (row.SourceSchemaSha256 != policy.SchemaSha256) return false;
        for (var index = 0; index < policy.Columns.Count; index++)
            if (row.Fields[index].Name != policy.Columns[index].Name ||
                row.Fields[index].Value.Disposition != policy.Columns[index].Disposition) return false;
        // Omitted provider details retain their original NULL/PRESENT marker.
        // An omission, empty text, or provider account incarnation is not absence.
        if (!Absent(7) || !Absent(8) || !Absent(10) || !Absent(14) ||
            !OmittedAbsent(9) || !OmittedAbsent(11) || !OmittedAbsent(12) || !OmittedAbsent(13)) return false;
        try
        {
            var id = Text(0, nullable: false)!;
            if (id.Length == 0) return false;
            var favorite = row.Fields[5].Value;
            if (favorite.Kind != ProfileTransferSqlValueKind.Integer || favorite.Presence != ProfileTransferSqlPresence.Present ||
                favorite.NumberBits is < 0 or > 1 || favorite.Text is not null || favorite.RelationKind is not null) return false;
            var emailsJson = Text(2, nullable: false, ProfileTransferSqlValueKind.ClosedStringListJson)!;
            using var document = JsonDocument.Parse(emailsJson, new JsonDocumentOptions { MaxDepth = 2 });
            var array = document.RootElement;
            if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 64) return false;
            var emails = new string[array.GetArrayLength()]; var ordinal = 0;
            foreach (var value in array.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (value.ValueKind != JsonValueKind.String) return false;
                var email = value.GetString()!;
                if (email.Length > 65536 || email.IndexOf('\0') >= 0) return false;
                emails[ordinal++] = email;
            }
            captured = new Contact(id, Text(1, nullable: false)!, Array.AsReadOnly(emails),
                Text(3, nullable: true), Text(4, nullable: true), favorite.NumberBits == 1,
                Text(6, nullable: true));
            return true;
        }
        catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException or OverflowException)
        { token.ThrowIfCancellationRequested(); captured = null; return false; }

        bool Absent(int index)
        {
            var value = row.Fields[index].Value;
            return value.Kind == ProfileTransferSqlValueKind.Null && value.Presence == ProfileTransferSqlPresence.Null &&
                value.Text is null && value.NumberBits == 0 && value.RelationKind is null;
        }
        bool OmittedAbsent(int index)
        {
            var value = row.Fields[index].Value;
            return value.Kind == ProfileTransferSqlValueKind.DetailsOmitted &&
                value.Disposition == ProfileTransferSqlDisposition.AuthorityDetailsOmitted &&
                value.Presence == ProfileTransferSqlPresence.Null && value.Text is null &&
                value.NumberBits == 0 && value.RelationKind is null;
        }
        string? Text(int index, bool nullable, ProfileTransferSqlValueKind kind = ProfileTransferSqlValueKind.Text)
        {
            token.ThrowIfCancellationRequested(); var value = row.Fields[index].Value;
            if (nullable && Absent(index)) return null;
            if (value.Kind != kind || value.NumberBits != 0 || value.RelationKind is not null || value.Text is not { } text ||
                value.Presence != (text.Length == 0 ? ProfileTransferSqlPresence.Empty : ProfileTransferSqlPresence.Present) ||
                text.Length > 65536 || text.IndexOf('\0') >= 0)
                throw new InvalidDataException("Unsupported ordinary local Contact projection.");
            return text;
        }
    }
}
