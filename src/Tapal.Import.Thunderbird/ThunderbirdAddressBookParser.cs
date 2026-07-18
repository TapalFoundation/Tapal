using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;

namespace Tapal.Import.Thunderbird;

public sealed record ThunderbirdAddressBookParseResult(
    IReadOnlyList<Contact> Contacts,
    IReadOnlyList<string> Errors);

public sealed class ThunderbirdAddressBookParser
{
    private static readonly Regex EmailRegex = new(
        @"[A-Z0-9._%+\-']+@[A-Z0-9.\-]+\.[A-Z]{2,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex LegacyKeyValueRegex = new(
        @"(?:^|[\s;,(])(?<key>\^?[A-Za-z0-9_.-]+)\s*[:=]\s*(?<value>[^;,\r\n)]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex LegacyParenthesizedKeyValueRegex = new(
        @"\((?<key>\^?[A-Za-z0-9_.-]+)=(?<value>[^)]*)\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] EmailPropertyNames =
    [
        "PrimaryEmail",
        "SecondEmail",
        "HomeEmail",
        "WorkEmail",
        "Email"
    ];

    private static readonly string[] DisplayPropertyNames =
    [
        "DisplayName",
        "FullName",
        "NickName",
        "FirstName",
        "LastName"
    ];

    private static readonly string[] OrganizationPropertyNames =
    [
        "Company",
        "Organization",
        "Org",
        "Department",
        "JobTitle"
    ];

    private static readonly string[] NotesPropertyNames =
    [
        "Notes",
        "Note",
        "Description"
    ];

    private static readonly HashSet<string> KnownPropertyNames = new(
        EmailPropertyNames
            .Concat(DisplayPropertyNames)
            .Concat(OrganizationPropertyNames)
            .Concat(NotesPropertyNames),
        StringComparer.OrdinalIgnoreCase);

    public async Task<ThunderbirdAddressBookParseResult> ParseAsync(
        IReadOnlyList<string> addressBookFiles,
        CancellationToken cancellationToken)
    {
        var drafts = new List<ContactDraft>();
        var draftsByEmail = new Dictionary<string, ContactDraft>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();

        foreach (var file in addressBookFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var seeds = file.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
                    ? await ParseSqliteAddressBookAsync(file, cancellationToken)
                    : await ParseLegacyMabAddressBookAsync(file, cancellationToken);
                foreach (var seed in seeds)
                {
                    AddSeed(drafts, draftsByEmail, seed);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                errors.Add($"{file}: contact import skipped: {exception.Message}");
            }
        }

        var contacts = drafts
            .Select(ToContact)
            .OrderBy(contact => contact.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new ThunderbirdAddressBookParseResult(contacts, errors);
    }

    private static async Task<IReadOnlyList<ContactSeed>> ParseSqliteAddressBookAsync(
        string file,
        CancellationToken cancellationToken)
    {
        SqliteRuntime.Initialize();
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = file,
            Mode = SqliteOpenMode.ReadOnly
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);

        var contacts = new List<ContactSeed>();
        if (await HasTableAsync(connection, "properties", cancellationToken))
        {
            contacts.AddRange(await ParseSqlitePropertiesTableAsync(connection, cancellationToken));
        }

        if (contacts.Count == 0)
        {
            contacts.AddRange(await ParseGenericSqliteTablesAsync(connection, cancellationToken));
        }

        return contacts;
    }

    private static async Task<IReadOnlyList<ContactSeed>> ParseSqlitePropertiesTableAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var columns = await ReadColumnNamesAsync(connection, "properties", cancellationToken);
        if (!columns.Contains("card") || !columns.Contains("name") || !columns.Contains("value"))
        {
            return [];
        }

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT card, name, value
            FROM properties
            WHERE value IS NOT NULL AND TRIM(value) <> ''
            ORDER BY card;
            """;

        var fieldsByCard = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var card = reader.GetValue(0)?.ToString() ?? string.Empty;
            var name = reader.GetValue(1)?.ToString() ?? string.Empty;
            var value = CleanValue(reader.GetValue(2)?.ToString() ?? string.Empty);
            if (string.IsNullOrWhiteSpace(card) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            if (!fieldsByCard.TryGetValue(card, out var fields))
            {
                fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                fieldsByCard[card] = fields;
            }

            AddField(fields, name, value);
        }

        return fieldsByCard.Values
            .Select(ToSeed)
            .Where(seed => seed.EmailAddresses.Count > 0)
            .ToArray();
    }

    private static async Task<IReadOnlyList<ContactSeed>> ParseGenericSqliteTablesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var contacts = new List<ContactSeed>();
        foreach (var table in await ReadUserTableNamesAsync(connection, cancellationToken))
        {
            var columns = await ReadColumnNamesAsync(connection, table, cancellationToken);
            if (columns.Count == 0)
            {
                continue;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM {QuoteIdentifier(table)} LIMIT 5000;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var values = new List<(string Name, string Value)>();
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    if (reader.IsDBNull(index))
                    {
                        continue;
                    }

                    var value = CleanValue(reader.GetValue(index)?.ToString() ?? string.Empty);
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        values.Add((reader.GetName(index), value));
                    }
                }

                var emails = values
                    .SelectMany(value => EmailRegex.Matches(value.Value).Select(match => match.Value))
                    .ToArray();
                if (emails.Length == 0)
                {
                    continue;
                }

                var displayName = values
                    .Where(value => LooksLikeDisplayColumn(value.Name) && !EmailRegex.IsMatch(value.Value))
                    .Select(value => value.Value)
                    .FirstOrDefault();
                var organization = values
                    .Where(value => LooksLikeOrganizationColumn(value.Name) && !EmailRegex.IsMatch(value.Value))
                    .Select(value => value.Value)
                    .FirstOrDefault();
                var notes = values
                    .Where(value => LooksLikeNotesColumn(value.Name) && !EmailRegex.IsMatch(value.Value))
                    .Select(value => value.Value)
                    .FirstOrDefault();
                contacts.Add(new ContactSeed(displayName ?? emails[0], emails, organization, notes));
            }
        }

        return contacts;
    }

    private static async Task<IReadOnlyList<ContactSeed>> ParseLegacyMabAddressBookAsync(
        string file,
        CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(file, Encoding.UTF8, cancellationToken);
        var aliases = ParseLegacyAliases(text);
        var contacts = new List<ContactSeed>();
        foreach (var chunk in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = ParseLegacyFields(chunk, aliases);
            var emails = ExtractEmails(fields)
                .Concat(EmailRegex.Matches(chunk).Select(match => match.Value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (emails.Length == 0)
            {
                continue;
            }

            contacts.Add(new ContactSeed(
                ResolveDisplayName(fields, emails),
                emails,
                ResolveOrganization(fields),
                ResolveNotes(fields)));
        }

        if (contacts.Count > 0)
        {
            return contacts;
        }

        return EmailRegex.Matches(text)
            .Select(match => match.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(email => new ContactSeed(email, [email]))
            .ToArray();
    }

    private static Dictionary<string, string> ParseLegacyAliases(string text)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in LegacyParenthesizedKeyValueRegex.Matches(text))
        {
            var key = match.Groups["key"].Value.TrimStart('^');
            var value = CleanValue(match.Groups["value"].Value);
            if (KnownPropertyNames.Contains(value))
            {
                aliases[key] = value;
            }
        }

        return aliases;
    }

    private static Dictionary<string, List<string>> ParseLegacyFields(
        string chunk,
        IReadOnlyDictionary<string, string> aliases)
    {
        var fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        AddLegacyMatches(fields, aliases, LegacyKeyValueRegex.Matches(chunk));
        AddLegacyMatches(fields, aliases, LegacyParenthesizedKeyValueRegex.Matches(chunk));
        return fields;
    }

    private static void AddLegacyMatches(
        Dictionary<string, List<string>> fields,
        IReadOnlyDictionary<string, string> aliases,
        MatchCollection matches)
    {
        foreach (Match match in matches)
        {
            var rawKey = match.Groups["key"].Value.TrimStart('^');
            var key = aliases.TryGetValue(rawKey, out var alias) ? alias : rawKey;
            if (!KnownPropertyNames.Contains(key) && !key.Contains("email", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = CleanValue(match.Groups["value"].Value);
            if (!string.IsNullOrWhiteSpace(value))
            {
                AddField(fields, key, value);
            }
        }
    }

    private static ContactSeed ToSeed(IReadOnlyDictionary<string, List<string>> fields)
    {
        var emails = ExtractEmails(fields).ToArray();
        return new ContactSeed(
            ResolveDisplayName(fields, emails),
            emails,
            ResolveOrganization(fields),
            ResolveNotes(fields));
    }

    private static IEnumerable<string> ExtractEmails(IReadOnlyDictionary<string, List<string>> fields)
    {
        foreach (var field in fields)
        {
            if (!field.Key.Contains("email", StringComparison.OrdinalIgnoreCase) &&
                !EmailPropertyNames.Contains(field.Key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var value in field.Value)
            {
                foreach (Match match in EmailRegex.Matches(value))
                {
                    yield return match.Value;
                }
            }
        }
    }

    private static string ResolveDisplayName(
        IReadOnlyDictionary<string, List<string>> fields,
        IReadOnlyList<string> emails)
    {
        if (TryFirstField(fields, "DisplayName", out var displayName) ||
            TryFirstField(fields, "FullName", out displayName) ||
            TryFirstField(fields, "NickName", out displayName))
        {
            return displayName;
        }

        var firstName = TryFirstField(fields, "FirstName", out var first) ? first : string.Empty;
        var lastName = TryFirstField(fields, "LastName", out var last) ? last : string.Empty;
        var name = $"{firstName} {lastName}".Trim();
        if (!string.IsNullOrWhiteSpace(name))
        {
            return name;
        }

        if (TryFirstField(fields, "Company", out var company))
        {
            return company;
        }

        return emails.FirstOrDefault() ?? "Thunderbird contact";
    }

    private static string? ResolveOrganization(IReadOnlyDictionary<string, List<string>> fields)
    {
        foreach (var name in OrganizationPropertyNames)
        {
            if (TryFirstField(fields, name, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static string? ResolveNotes(IReadOnlyDictionary<string, List<string>> fields)
    {
        foreach (var name in NotesPropertyNames)
        {
            if (TryFirstField(fields, name, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static bool TryFirstField(
        IReadOnlyDictionary<string, List<string>> fields,
        string name,
        out string value)
    {
        if (fields.TryGetValue(name, out var values))
        {
            value = values.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item)) ?? string.Empty;
            return !string.IsNullOrWhiteSpace(value);
        }

        value = string.Empty;
        return false;
    }

    private static void AddSeed(
        List<ContactDraft> drafts,
        Dictionary<string, ContactDraft> draftsByEmail,
        ContactSeed seed)
    {
        var emails = seed.EmailAddresses
            .Select(NormalizeEmail)
            .Where(email => !string.IsNullOrWhiteSpace(email))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (emails.Length == 0)
        {
            return;
        }

        var draft = emails
            .Select(email => draftsByEmail.TryGetValue(email, out var existing) ? existing : null)
            .FirstOrDefault(existing => existing is not null);
        if (draft is null)
        {
            draft = new ContactDraft();
            drafts.Add(draft);
        }

        draft.Merge(seed.DisplayName, emails, seed.Organization, seed.Notes);
        foreach (var email in draft.EmailAddresses)
        {
            draftsByEmail[email] = draft;
        }
    }

    private static Contact ToContact(ContactDraft draft)
    {
        var emails = draft.EmailAddresses.ToArray();
        var primaryEmail = emails.FirstOrDefault() ?? draft.DisplayName;
        return new Contact(
            $"thunderbird-contact-{StableId(primaryEmail)}",
            CleanDisplayName(draft.DisplayName, primaryEmail),
            emails,
            draft.Organization,
            draft.Notes);
    }

    private static string CleanDisplayName(string displayName, string primaryEmail)
    {
        var clean = CleanValue(displayName);
        if (string.IsNullOrWhiteSpace(clean) || clean.Contains('@', StringComparison.Ordinal))
        {
            return primaryEmail;
        }

        return clean;
    }

    private static string CleanValue(string value)
    {
        var cleaned = value.Trim().Trim('"', '\'');
        cleaned = Regex.Replace(cleaned, @"\$([0-9A-Fa-f]{2})", "%$1", RegexOptions.CultureInvariant);
        try
        {
            return Uri.UnescapeDataString(cleaned).Trim();
        }
        catch (UriFormatException)
        {
            return cleaned;
        }
    }

    private static string NormalizeEmail(string email) =>
        EmailRegex.Match(email.Trim()).Value.ToLowerInvariant();

    private static bool LooksLikeDisplayColumn(string name) =>
        name.Contains("name", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("display", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("company", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeOrganizationColumn(string name) =>
        name.Contains("company", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("organization", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("department", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("job", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeNotesColumn(string name) =>
        name.Contains("note", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("description", StringComparison.OrdinalIgnoreCase);

    private static void AddField(Dictionary<string, List<string>> fields, string name, string value)
    {
        if (!fields.TryGetValue(name, out var values))
        {
            values = [];
            fields[name] = values;
        }

        values.Add(value);
    }

    private static async Task<bool> HasTableAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        command.Parameters.AddWithValue("$name", tableName);
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<IReadOnlyList<string>> ReadUserTableNamesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var tables = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT name
            FROM sqlite_master
            WHERE type = 'table'
              AND name NOT LIKE 'sqlite_%'
            ORDER BY name;
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static async Task<HashSet<string>> ReadColumnNamesAsync(
        SqliteConnection connection,
        string tableName,
        CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({QuoteIdentifier(tableName)});";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static string QuoteIdentifier(string identifier) =>
        '"' + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';

    private static string StableId(string value) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();

    private sealed record ContactSeed(
        string DisplayName,
        IReadOnlyList<string> EmailAddresses,
        string? Organization = null,
        string? Notes = null);

    private sealed class ContactDraft
    {
        private readonly List<string> emailAddresses = [];

        public string DisplayName { get; private set; } = string.Empty;

        public string? Organization { get; private set; }

        public string? Notes { get; private set; }

        public IReadOnlyList<string> EmailAddresses => emailAddresses;

        public void Merge(string displayName, IReadOnlyList<string> emails, string? organization, string? notes)
        {
            var cleanDisplayName = CleanValue(displayName);
            if (IsBetterDisplayName(cleanDisplayName, DisplayName))
            {
                DisplayName = cleanDisplayName;
            }

            var cleanOrganization = CleanValue(organization ?? string.Empty);
            if (IsBetterProfileText(cleanOrganization, Organization))
            {
                Organization = cleanOrganization;
            }

            var cleanNotes = CleanValue(notes ?? string.Empty);
            if (IsBetterProfileText(cleanNotes, Notes))
            {
                Notes = cleanNotes;
            }

            foreach (var email in emails)
            {
                if (!emailAddresses.Contains(email, StringComparer.OrdinalIgnoreCase))
                {
                    emailAddresses.Add(email);
                }
            }
        }

        private static bool IsBetterDisplayName(string candidate, string current)
        {
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Contains('@', StringComparison.Ordinal))
            {
                return false;
            }

            return string.IsNullOrWhiteSpace(current) ||
                current.Contains('@', StringComparison.Ordinal) ||
                candidate.Length > current.Length;
        }

        private static bool IsBetterProfileText(string candidate, string? current)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return false;
            }

            return string.IsNullOrWhiteSpace(current) || candidate.Length > current.Length;
        }
    }
}
