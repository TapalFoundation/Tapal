using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Tapal.Core.Domain;
using Tapal.Data.Store.Sqlite;
using Tapal.Platform;

namespace Tapal.Import.Thunderbird;

public sealed record ThunderbirdAddressBookParseResult(
    IReadOnlyList<Contact> Contacts,
    IReadOnlyList<string> Errors)
{
    public bool IsComplete { get; init; } = true;
    public int ReviewCount { get; init; }
}

public sealed record ThunderbirdAddressBookLimits(
    LocalSourceTextLimits Text,
    int MaximumFiles,
    int MaximumAliases,
    int MaximumContacts,
    int MaximumEmailsPerContact,
    int MaximumValuesPerContact,
    int MaximumFieldCharacters,
    int MaximumRetainedCharacters,
    int MaximumMatchOperations,
    int MaximumDiagnostics)
{
    public ThunderbirdSqliteAddressBookLimits Sqlite { get; init; } = ThunderbirdSqliteAddressBookLimits.Default;

    public static ThunderbirdAddressBookLimits Default { get; } = new(
        new(16 * 1024 * 1024, 16 * 1024 * 1024, 64 * 1024, 250_000),
        128, 8192, 100_000, 32, 128, 64 * 1024, 32 * 1024 * 1024, 1_000_000, 256);

    public void Validate()
    {
        ArgumentNullException.ThrowIfNull(Text);
        ArgumentNullException.ThrowIfNull(Sqlite);
        Text.Validate();
        Sqlite.Validate();
        if (MaximumFiles <= 0 || MaximumAliases <= 0 || MaximumContacts <= 0 ||
            MaximumEmailsPerContact <= 0 || MaximumValuesPerContact <= 0 || MaximumFieldCharacters <= 0 ||
            MaximumRetainedCharacters <= 0 || MaximumRetainedCharacters > Array.MaxLength ||
            MaximumFieldCharacters > MaximumRetainedCharacters || MaximumMatchOperations <= 0 || MaximumDiagnostics < 2)
            throw new ArgumentOutOfRangeException(nameof(ThunderbirdAddressBookLimits));
    }
}

public sealed class ThunderbirdAddressBookParser
{
    private static readonly Regex EmailRegex = new(
        @"[A-Z0-9._%+\-']+@[A-Z0-9.\-]+\.[A-Z]{2,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly Regex LegacyKeyValueRegex = new(
        @"(?:^|[\s;,(])(?<key>\^?[A-Za-z0-9_.-]+)\s*[:=]\s*(?<value>[^;,\r\n)]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly Regex LegacyParenthesizedKeyValueRegex = new(
        @"\((?<key>\^?[A-Za-z0-9_.-]+)=(?<value>[^)]*)\)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

    private static readonly Regex EscapedByteRegex = new(
        @"\$([0-9A-Fa-f]{2})", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));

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

    public Task<ThunderbirdAddressBookParseResult> ParseAsync(
        IReadOnlyList<string> addressBookFiles, CancellationToken cancellationToken) =>
        ParseAsync(addressBookFiles, ThunderbirdAddressBookLimits.Default, cancellationToken);

    public Task<ThunderbirdAddressBookParseResult> ParseAsync(
        IReadOnlyList<string> addressBookFiles, ThunderbirdAddressBookLimits limits,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(addressBookFiles);
        ArgumentNullException.ThrowIfNull(limits);
        limits.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = limits with { Text = limits.Text with { }, Sqlite = limits.Sqlite with { } };
        var count = Math.Min(addressBookFiles.Count, snapshot.MaximumFiles);
        var files = new List<string>(count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = addressBookFiles[index];
            ArgumentException.ThrowIfNullOrWhiteSpace(file);
            if (file.Length > 32768 || file.IndexOf('\0') >= 0)
                throw new ArgumentException("Invalid address-book source path.", nameof(addressBookFiles));
            if (seen.Add(file)) files.Add(file);
        }
        return ParseCoreAsync(files.ToArray(), snapshot, addressBookFiles.Count > count, cancellationToken);
    }

    private static async Task<ThunderbirdAddressBookParseResult> ParseCoreAsync(
        string[] files, ThunderbirdAddressBookLimits limits, bool inputListLimited, CancellationToken cancellationToken)
    {
        var drafts = new List<ContactDraft>();
        var draftsByEmail = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();
        var retainedCharacters = 0L;
        var reviews = 0;
        void Review(string detail)
        {
            reviews = checked(reviews + 1);
            if (errors.Count < limits.MaximumDiagnostics - 1) errors.Add(detail);
            else if (errors.Count == limits.MaximumDiagnostics - 1)
                errors.Add("Additional address-book details were omitted; review count and incomplete state are retained.");
        }
        if (inputListLimited) Review("Address-book source file limit reached; remaining sources were not read.");
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Native SQLite source/WAL admission remains pending. Query work
                // and complete-file projection are bounded independently here.
                var seeds = file.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
                    ? await Task.Run(() => ParseSqliteAddressBookAsync(file, limits, cancellationToken), cancellationToken)
                    : await ParseLegacyMabAddressBookAsync(file, limits, cancellationToken);
                MergeFileSeeds(drafts, draftsByEmail, seeds, limits, ref retainedCharacters, cancellationToken);
            }
            catch (Exception error) when (
                (error is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or
                    RegexMatchTimeoutException or SqliteException) &&
                error is not SourceAdmissionException { Reason: SourceAdmissionFailureReason.UnsupportedPlatform })
            {
                cancellationToken.ThrowIfCancellationRequested();
                Review(error is InvalidDataException or RegexMatchTimeoutException or LocalSourceTextLimitException or
                    SourceAdmissionException { Reason: SourceAdmissionFailureReason.TooLarge }
                    ? "An address-book source exceeded a parsing/resource limit; the entire file was held."
                    : "An address-book source could not be read or parsed; the entire file was held.");
            }
        }
        var contacts = new List<Contact>(drafts.Count);
        foreach (var draft in drafts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            contacts.Add(ToContact(draft));
        }
        contacts.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.DisplayName, right.DisplayName));
        cancellationToken.ThrowIfCancellationRequested();
        return new(Array.AsReadOnly(contacts.ToArray()), Array.AsReadOnly(errors.ToArray()))
        { IsComplete = reviews == 0, ReviewCount = reviews };
    }

    private static async Task<IReadOnlyList<ContactSeed>> ParseSqliteAddressBookAsync(
        string file, ThunderbirdAddressBookLimits limits, CancellationToken cancellationToken)
    {
        SqliteRuntime.Initialize();
        // This intentionally retains normal SQLite WAL handling. It is NOT
        // native regular-file admission or an admitted snapshot of source files.
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false,
            Cache = SqliteCacheMode.Private, DefaultTimeout = limits.Sqlite.BusyTimeoutSeconds
        }.ToString());
        await connection.OpenAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var budget = new SqliteProjectionBudget(connection, limits, cancellationToken);
        SqliteTransaction? transaction = null;
        Exception? primaryFailure = null;
        try
        {
            connection.EnableExtensions(false);
            await RequireSqliteSettingAsync(connection, "trusted_schema", 0, budget, cancellationToken);
            await RequireSqliteSettingAsync(connection, "query_only", 1, budget, cancellationToken);
            transaction = connection.BeginTransaction(deferred: true);
            budget.Transaction = transaction;
            var tables = await ReadUserTableNamesAsync(connection, budget, cancellationToken);
            var contacts = new List<ContactSeed>();
            if (tables.Contains("properties", StringComparer.OrdinalIgnoreCase))
                contacts.AddRange(await ParseSqlitePropertiesTableAsync(connection, limits, budget, cancellationToken));
            if (contacts.Count == 0)
                contacts.AddRange(await ParseGenericSqliteTablesAsync(connection, tables, limits, budget, cancellationToken));
            budget.Check();
            // No source writes and no contact merge occur inside this read transaction.
            return contacts;
        }
        catch (Exception error)
        {
            primaryFailure = error;
            budget.Check(); // Distinguish cancellation/work exhaustion from source errors.
            if (error is SqliteException { SqliteErrorCode: SQLitePCL.raw.SQLITE_TOOBIG })
                throw new InvalidDataException("SQLite native value or SQL limit reached.", error);
            throw;
        }
        finally
        {
            // Statements/readers have unwound. Remove cancellation callbacks
            // BEFORE rollback: cleanup must not be interrupted by the same token.
            budget.Dispose();
            budget.Transaction = null;
            try { transaction?.Dispose(); }
            catch when (primaryFailure is not null) { /* Preserve the primary read failure. */ }
        }
    }

    private static async Task RequireSqliteSettingAsync(SqliteConnection connection, string name,
        int expected, SqliteProjectionBudget budget, CancellationToken cancellationToken)
    {
        using (var set = budget.Command(connection, $"PRAGMA {name} = {expected};"))
            await set.ExecuteNonQueryAsync(cancellationToken);
        using var read = budget.Command(connection, $"PRAGMA {name};");
        var actual = await read.ExecuteScalarAsync(cancellationToken);
        budget.Check();
        if (actual is not long value || value != expected)
            throw new FormatException("Required SQLite query protection is unavailable.");
    }

    private static async Task<IReadOnlyList<ContactSeed>> ParseSqlitePropertiesTableAsync(
        SqliteConnection connection, ThunderbirdAddressBookLimits limits,
        SqliteProjectionBudget budget, CancellationToken cancellationToken)
    {
        var columns = await ReadColumnNamesAsync(connection, "properties", budget, cancellationToken);
        if (!columns.Contains("card") || !columns.Contains("name") || !columns.Contains("value")) return [];
        using var command = budget.Command(connection, "SELECT card, name, value FROM properties;");
        var stagedRows = new List<(string Card, string Name, string Value, int Order)>();
        long stagedCharacters = 0;
        using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                budget.Row();
                var card = budget.Text(reader, 0);
                var name = budget.Text(reader, 1);
                budget.RegexWork.Next();
                var value = CleanValue(budget.Text(reader, 2));
                CheckField(value, limits);
                if (string.IsNullOrWhiteSpace(card) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(value)) continue;
                stagedCharacters = checked(stagedCharacters + card.Length + name.Length + value.Length);
                if (stagedCharacters > limits.MaximumRetainedCharacters)
                    throw new InvalidDataException("SQLite staged property text limit reached.");
                stagedRows.Add((card, name, value, stagedRows.Count));
            }
        }
        // A source ORDER BY can sort an arbitrarily large table before the first
        // managed limit check. Sort only this already bounded complete staging.
        budget.Check();
        stagedRows.Sort((left, right) =>
        {
            var order = StringComparer.Ordinal.Compare(left.Card, right.Card);
            return order != 0 ? order : left.Order.CompareTo(right.Order);
        });
        budget.Check();
        var fieldsByCard = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.OrdinalIgnoreCase);
        var valuesByCard = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long retained = 0;
        foreach (var (card, name, value, _) in stagedRows)
        {
            budget.Check();
            if (!fieldsByCard.TryGetValue(card, out var fields))
            {
                if (fieldsByCard.Count >= limits.MaximumContacts)
                    throw new InvalidDataException("SQLite card limit reached.");
                fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                fieldsByCard.Add(card, fields);
                valuesByCard.Add(card, 0);
                retained = checked(retained + card.Length);
            }
            if (valuesByCard[card] >= limits.MaximumValuesPerContact)
                throw new InvalidDataException("SQLite card value limit reached.");
            valuesByCard[card]++;
            retained = checked(retained + name.Length + value.Length);
            if (retained > limits.MaximumRetainedCharacters)
                throw new InvalidDataException("SQLite grouped text limit reached.");
            AddField(fields, name, value);
        }
        var contacts = new List<ContactSeed>();
        long projected = 0;
        foreach (var fields in fieldsByCard.Values)
        {
            budget.Check();
            var emails = ExtractSqliteEmails(fields.Where(field =>
                    field.Key.Contains("email", StringComparison.OrdinalIgnoreCase) ||
                    EmailPropertyNames.Contains(field.Key, StringComparer.OrdinalIgnoreCase))
                .SelectMany(field => field.Value), limits, budget);
            if (emails.Count == 0) continue;
            var seed = new ContactSeed(ResolveDisplayName(fields, emails), emails,
                ResolveOrganization(fields), ResolveNotes(fields));
            AddSqliteSeed(contacts, seed, limits, ref projected, cancellationToken);
        }
        return contacts;
    }

    private static async Task<IReadOnlyList<ContactSeed>> ParseGenericSqliteTablesAsync(
        SqliteConnection connection, IReadOnlyList<string> tables, ThunderbirdAddressBookLimits limits,
        SqliteProjectionBudget budget, CancellationToken cancellationToken)
    {
        var contacts = new List<ContactSeed>();
        long projected = 0;
        foreach (var table in tables)
        {
            budget.Check();
            var columns = await ReadColumnNamesAsync(connection, table, budget, cancellationToken);
            if (columns.Count == 0) continue;
            // No silent 5000-row prefix: the shared row budget detects overflow
            // and holds the entire source file before any contacts are merged.
            using var command = budget.Command(connection, $"SELECT * FROM {QuoteIdentifier(table)};");
            using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (reader.FieldCount > limits.Sqlite.MaximumColumns)
                throw new InvalidDataException("SQLite result column limit reached.");
            var names = new string[reader.FieldCount];
            for (var index = 0; index < names.Length; index++)
            {
                budget.Check();
                names[index] = reader.GetName(index);
                CheckField(names[index], limits);
            }
            while (await reader.ReadAsync(cancellationToken))
            {
                budget.Row();
                var values = new List<(string Name, string Value)>();
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    budget.RegexWork.Next();
                    var value = CleanValue(budget.Text(reader, index));
                    CheckField(value, limits);
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    if (values.Count >= limits.MaximumValuesPerContact)
                        throw new InvalidDataException("SQLite row value limit reached.");
                    values.Add((names[index], value));
                }
                var emails = ExtractSqliteEmails(values.Select(value => value.Value), limits, budget);
                if (emails.Count == 0) continue;
                string? Pick(Func<string, bool> predicate)
                {
                    foreach (var value in values)
                    {
                        budget.Check();
                        if (!predicate(value.Name)) continue;
                        budget.RegexWork.Next();
                        if (!EmailRegex.IsMatch(value.Value)) return value.Value;
                    }
                    return null;
                }
                var seed = new ContactSeed(Pick(LooksLikeDisplayColumn) ?? emails[0], emails,
                    Pick(LooksLikeOrganizationColumn), Pick(LooksLikeNotesColumn));
                AddSqliteSeed(contacts, seed, limits, ref projected, cancellationToken);
            }
        }
        return contacts;
    }

    private static IReadOnlyList<string> ExtractSqliteEmails(IEnumerable<string> values,
        ThunderbirdAddressBookLimits limits, SqliteProjectionBudget budget)
    {
        var emails = new List<string>();
        foreach (var value in values)
        {
            budget.RegexWork.Next();
            foreach (var match in Matches(EmailRegex, value, budget.RegexWork))
            {
                if (emails.Count >= limits.MaximumEmailsPerContact)
                    throw new InvalidDataException("SQLite contact email limit reached.");
                CheckField(match.Value, limits);
                emails.Add(match.Value);
            }
        }
        return emails;
    }

    private static void AddSqliteSeed(List<ContactSeed> contacts, ContactSeed seed,
        ThunderbirdAddressBookLimits limits, ref long projected, CancellationToken cancellationToken)
    {
        ValidateSeed(seed, limits, cancellationToken);
        projected = checked(projected + SeedCharacters(seed));
        if (contacts.Count >= limits.MaximumContacts || projected > limits.MaximumRetainedCharacters)
            throw new InvalidDataException("SQLite contact projection limit reached.");
        contacts.Add(seed);
    }

    private static async Task<IReadOnlyList<ContactSeed>> ParseLegacyMabAddressBookAsync(
        string file, ThunderbirdAddressBookLimits limits, CancellationToken cancellationToken)
    {
        var text = await BoundedLocalTextReader.ReadAsync(file, limits.Text,
            SourceDirectoryLinkPolicy.Reject, cancellationToken);
        var budget = new MabWorkBudget(limits.MaximumMatchOperations, cancellationToken);
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in Matches(LegacyParenthesizedKeyValueRegex, text, budget))
        {
            CheckMatchFields(match, limits);
            var key = match.Groups["key"].Value.TrimStart('^');
            var value = CleanValue(match.Groups["value"].Value);
            CheckField(key, limits); CheckField(value, limits);
            if (!KnownPropertyNames.Contains(value)) continue;
            if (!aliases.ContainsKey(key) && aliases.Count >= limits.MaximumAliases)
                throw new InvalidDataException("MAB alias limit reached.");
            aliases[key] = value;
        }
        var contacts = new List<ContactSeed>();
        long stagedCharacters = 0;
        using var lines = new StringReader(text);
        while (await lines.ReadLineAsync(cancellationToken) is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = line.Trim();
            if (chunk.Length == 0) continue;
            var fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var valueCount = 0;
            AddLegacyMatches(fields, aliases, Matches(LegacyKeyValueRegex, chunk, budget), limits, ref valueCount);
            AddLegacyMatches(fields, aliases, Matches(LegacyParenthesizedKeyValueRegex, chunk, budget), limits, ref valueCount);
            var emails = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddEmail(string value)
            {
                CheckField(value, limits);
                if (!seen.Add(value)) return;
                if (emails.Count >= limits.MaximumEmailsPerContact) throw new InvalidDataException("MAB email limit reached.");
                emails.Add(value);
            }
            foreach (var field in fields)
                if (field.Key.Contains("email", StringComparison.OrdinalIgnoreCase) ||
                    EmailPropertyNames.Contains(field.Key, StringComparer.OrdinalIgnoreCase))
                    foreach (var value in field.Value)
                        foreach (var match in Matches(EmailRegex, value, budget)) AddEmail(match.Value);
            foreach (var match in Matches(EmailRegex, chunk, budget)) AddEmail(match.Value);
            if (emails.Count == 0) continue;
            var seed = new ContactSeed(ResolveDisplayName(fields, emails), emails.ToArray(),
                ResolveOrganization(fields), ResolveNotes(fields));
            ValidateSeed(seed, limits, cancellationToken);
            stagedCharacters = checked(stagedCharacters + SeedCharacters(seed));
            if (contacts.Count >= limits.MaximumContacts || stagedCharacters > limits.MaximumRetainedCharacters)
                throw new InvalidDataException("MAB contact projection limit reached.");
            contacts.Add(seed);
        }
        if (contacts.Count > 0) return contacts;
        // Retain the old whole-text email fallback, under the same work/output caps.
        var fallbackSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in Matches(EmailRegex, text, budget))
        {
            var email = match.Value;
            if (!fallbackSeen.Add(email)) continue;
            CheckField(email, limits);
            stagedCharacters = checked(stagedCharacters + 2L * email.Length);
            if (contacts.Count >= limits.MaximumContacts || stagedCharacters > limits.MaximumRetainedCharacters)
                throw new InvalidDataException("MAB fallback contact limit reached.");
            contacts.Add(new(email, [email]));
        }
        return contacts;
    }

    private static IEnumerable<Match> Matches(Regex regex, string text, MabWorkBudget budget)
    {
        budget.Check();
        for (var match = regex.Match(text); match.Success; match = match.NextMatch())
        {
            budget.Next();
            yield return match;
            budget.Check();
        }
    }

    private sealed class MabWorkBudget(int maximum, CancellationToken cancellationToken)
    {
        private int operations;
        internal void Check() => cancellationToken.ThrowIfCancellationRequested();
        internal void Next()
        {
            Check();
            if (operations >= maximum) throw new InvalidDataException("MAB match work limit reached.");
            operations++;
        }
    }

    private static void AddLegacyMatches(Dictionary<string, List<string>> fields,
        IReadOnlyDictionary<string, string> aliases, IEnumerable<Match> matches,
        ThunderbirdAddressBookLimits limits, ref int count)
    {
        foreach (var match in matches)
        {
            CheckMatchFields(match, limits);
            var rawKey = match.Groups["key"].Value.TrimStart('^');
            var key = aliases.TryGetValue(rawKey, out var alias) ? alias : rawKey;
            if (!KnownPropertyNames.Contains(key) && !key.Contains("email", StringComparison.OrdinalIgnoreCase)) continue;
            var value = CleanValue(match.Groups["value"].Value);
            CheckField(key, limits); CheckField(value, limits);
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (count >= limits.MaximumValuesPerContact) throw new InvalidDataException("MAB field value limit reached.");
            count++;
            AddField(fields, key, value);
        }
    }

    private static void CheckMatchFields(Match match, ThunderbirdAddressBookLimits limits)
    {
        if (match.Groups["key"].Length > limits.MaximumFieldCharacters ||
            match.Groups["value"].Length > limits.MaximumFieldCharacters)
            throw new InvalidDataException("MAB raw field character limit reached.");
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

    private static void MergeFileSeeds(
        List<ContactDraft> drafts, Dictionary<string, int> draftsByEmail,
        IReadOnlyList<ContactSeed> seeds, ThunderbirdAddressBookLimits limits,
        ref long retainedCharacters, CancellationToken cancellationToken)
    {
        if (seeds.Count > limits.MaximumContacts) throw new InvalidDataException("Address-book seed limit reached.");
        // Clone only changed entries. No whole-run copy or mutation of a prior
        // file's contacts occurs until this entire file validates successfully.
        var changed = new Dictionary<int, ContactDraft>();
        var aliases = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var originalCount = drafts.Count;
        var added = 0;
        var projectedCharacters = retainedCharacters;
        foreach (var seed in seeds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateSeed(seed, limits, cancellationToken);
            var emails = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sourceEmail in seed.EmailAddresses)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var email = NormalizeEmail(sourceEmail);
                if (!string.IsNullOrWhiteSpace(email) && seen.Add(email)) emails.Add(email);
            }
            if (emails.Count == 0) continue;
            var index = -1;
            foreach (var email in emails)
                if (aliases.TryGetValue(email, out index) || draftsByEmail.TryGetValue(email, out index)) break;
                else index = -1;
            ContactDraft draft;
            if (index < 0)
            {
                if ((long)originalCount + added >= limits.MaximumContacts)
                    throw new InvalidDataException("Address-book merged contact limit reached.");
                index = originalCount + added++;
                draft = new ContactDraft();
                changed.Add(index, draft);
            }
            else if (!changed.TryGetValue(index, out draft!))
            {
                draft = drafts[index].Clone();
                changed.Add(index, draft);
            }
            var before = draft.RetainedCharacters;
            draft.Merge(seed.DisplayName, emails, seed.Organization, seed.Notes);
            if (draft.EmailAddresses.Count > limits.MaximumEmailsPerContact ||
                (long)draft.EmailAddresses.Count + 3 > limits.MaximumValuesPerContact)
                throw new InvalidDataException("Address-book merged contact field limit reached.");
            CheckField(draft.DisplayName, limits);
            CheckField(draft.Organization, limits);
            CheckField(draft.Notes, limits);
            projectedCharacters = checked(projectedCharacters + draft.RetainedCharacters - before);
            if (projectedCharacters > limits.MaximumRetainedCharacters)
                throw new InvalidDataException("Address-book retained text limit reached.");
            foreach (var email in draft.EmailAddresses) aliases[email] = index;
        }
        cancellationToken.ThrowIfCancellationRequested();
        // From here only the already bounded, validated staged changes publish.
        // Allocation failures abort the operation; they are not source skips.
        foreach (var item in changed)
            if (item.Key < originalCount) drafts[item.Key] = item.Value;
        for (var index = 0; index < added; index++) drafts.Add(changed[originalCount + index]);
        foreach (var item in aliases) draftsByEmail[item.Key] = item.Value;
        retainedCharacters = projectedCharacters;
    }

    private static void ValidateSeed(ContactSeed seed, ThunderbirdAddressBookLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CheckField(seed.DisplayName, limits); CheckField(seed.Organization, limits); CheckField(seed.Notes, limits);
        if (seed.EmailAddresses.Count > limits.MaximumEmailsPerContact ||
            (long)seed.EmailAddresses.Count + 3 > limits.MaximumValuesPerContact)
            throw new InvalidDataException("Address-book contact field limit reached.");
        foreach (var email in seed.EmailAddresses)
        { cancellationToken.ThrowIfCancellationRequested(); CheckField(email, limits); }
    }

    private static void CheckField(string? value, ThunderbirdAddressBookLimits limits)
    {
        if (value is not null && value.Length > limits.MaximumFieldCharacters)
            throw new InvalidDataException("Address-book field character limit reached.");
    }

    private static long SeedCharacters(ContactSeed seed) =>
        (long)seed.DisplayName.Length + (seed.Organization?.Length ?? 0) + (seed.Notes?.Length ?? 0) +
        seed.EmailAddresses.Sum(email => (long)email.Length);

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
        cleaned = EscapedByteRegex.Replace(cleaned, "%$1");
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

    private static async Task<IReadOnlyList<string>> ReadUserTableNamesAsync(
        SqliteConnection connection, SqliteProjectionBudget budget, CancellationToken cancellationToken)
    {
        var tables = new List<string>();
        using var command = budget.Command(connection, "PRAGMA table_list;");
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (reader.FieldCount < 6)
            throw new FormatException("SQLite table-kind inspection is unavailable.");
        while (await reader.ReadAsync(cancellationToken))
        {
            budget.Row();
            var schema = budget.Text(reader, 0);
            var name = budget.Text(reader, 1);
            var kind = budget.Text(reader, 2);
            if (schema != "main" || name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)) continue;
            if (kind is "virtual" or "shadow")
                throw new FormatException("Virtual address-book tables need manual review.");
            if (kind != "table") continue;
            if (tables.Count >= budget.Limits.MaximumTables)
                throw new InvalidDataException("SQLite table limit reached.");
            tables.Add(name);
        }
        tables.Sort(StringComparer.Ordinal);
        return tables;
    }

    private static async Task<HashSet<string>> ReadColumnNamesAsync(
        SqliteConnection connection, string tableName, SqliteProjectionBudget budget,
        CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var command = budget.Command(connection, $"PRAGMA table_xinfo({QuoteIdentifier(tableName)});");
        using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (reader.FieldCount < 7) throw new FormatException("SQLite column-kind inspection is unavailable.");
        while (await reader.ReadAsync(cancellationToken))
        {
            budget.Row();
            if (reader.GetInt64(6) != 0)
                throw new FormatException("Generated or hidden address-book columns need manual review.");
            if (columns.Count >= budget.Limits.MaximumColumns)
                throw new InvalidDataException("SQLite column limit reached.");
            columns.Add(budget.Text(reader, 1));
        }
        return columns;
    }

    private sealed class SqliteProjectionBudget : IDisposable
    {
        private readonly SqliteConnection connection;
        private readonly ThunderbirdAddressBookLimits common;
        private readonly CancellationToken cancellationToken;
        private readonly SQLitePCL.delegate_progress progress;
        private long steps;
        private long bytes;
        private int rows;
        private bool workExceeded;
        private bool disposed;
        public ThunderbirdSqliteAddressBookLimits Limits => common.Sqlite;
        public SqliteTransaction? Transaction { get; set; }
        public MabWorkBudget RegexWork { get; }

        internal SqliteProjectionBudget(SqliteConnection connection, ThunderbirdAddressBookLimits common,
            CancellationToken cancellationToken)
        {
            this.connection = connection;
            this.common = common;
            this.cancellationToken = cancellationToken;
            RegexWork = new(common.MaximumMatchOperations, cancellationToken);
            var handle = connection.Handle!;
            SetLimit(SQLitePCL.raw.SQLITE_LIMIT_LENGTH, Limits.MaximumRowBytes);
            SetLimit(SQLitePCL.raw.SQLITE_LIMIT_SQL_LENGTH, Limits.MaximumSqlBytes);
            SetLimit(SQLitePCL.raw.SQLITE_LIMIT_COLUMN, Limits.MaximumColumns);
            SetLimit(SQLitePCL.raw.SQLITE_LIMIT_EXPR_DEPTH, 100);
            SetLimit(SQLitePCL.raw.SQLITE_LIMIT_COMPOUND_SELECT, 10);
            SetLimit(SQLitePCL.raw.SQLITE_LIMIT_VDBE_OP, 100_000);
            SetLimit(SQLitePCL.raw.SQLITE_LIMIT_ATTACHED, 0);
            SetLimit(SQLitePCL.raw.SQLITE_LIMIT_WORKER_THREADS, 0);
            progress = _ =>
            {
                // Never throw through a native callback. The managed boundary
                // translates interrupt back to cancellation or resource hold.
                if (cancellationToken.IsCancellationRequested) return 1;
                if (steps > Limits.MaximumVirtualMachineSteps - Limits.ProgressInterval)
                { workExceeded = true; return 1; }
                steps += Limits.ProgressInterval;
                return 0;
            };
            SQLitePCL.raw.sqlite3_progress_handler(handle, Limits.ProgressInterval, progress, this);
            void SetLimit(int kind, int value)
            {
                SQLitePCL.raw.sqlite3_limit(handle, kind, value);
                var applied = SQLitePCL.raw.sqlite3_limit(handle, kind, -1);
                if (applied < 0 || applied > value)
                    throw new FormatException("SQLite query limits are unavailable.");
            }
        }

        public void Check()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (workExceeded) throw new InvalidDataException("SQLite virtual-machine work limit reached.");
        }

        public void Row()
        {
            Check();
            if (rows >= Limits.MaximumRows) throw new InvalidDataException("SQLite observed-row limit reached.");
            rows++;
        }

        public string Text(SqliteDataReader reader, int ordinal)
        {
            Check();
            var statement = reader.Handle;
            var type = SQLitePCL.raw.sqlite3_column_type(statement, ordinal);
            if (type == SQLitePCL.raw.SQLITE_NULL) return string.Empty;
            // Legacy GetValue().ToString() never projected BLOB bytes as contact
            // text. Skip them without allocating a managed byte array.
            if (type == SQLitePCL.raw.SQLITE_BLOB) return string.Empty;
            var length = SQLitePCL.raw.sqlite3_column_bytes(statement, ordinal);
            if (length < 0 || length > Limits.MaximumCellBytes || bytes > Limits.MaximumObservedTextBytes - length)
                throw new InvalidDataException("SQLite text byte limit reached.");
            bytes += length;
            var value = reader.GetValue(ordinal)?.ToString() ?? string.Empty;
            CheckField(value, common);
            return value;
        }

        public SqliteCommand Command(SqliteConnection source, string text)
        {
            Check();
            if (Encoding.UTF8.GetByteCount(text) > Limits.MaximumSqlBytes)
                throw new InvalidDataException("SQLite query text limit reached.");
            var command = source.CreateCommand();
            command.CommandText = text;
            command.Transaction = Transaction;
            return command;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            SQLitePCL.raw.sqlite3_progress_handler(connection.Handle!, 0, null!, null!);
            GC.KeepAlive(progress);
        }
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

        internal long RetainedCharacters => (long)DisplayName.Length +
            (Organization?.Length ?? 0) + (Notes?.Length ?? 0) + emailAddresses.Sum(email => (long)email.Length);

        internal ContactDraft Clone()
        {
            var clone = new ContactDraft { DisplayName = DisplayName, Organization = Organization, Notes = Notes };
            clone.emailAddresses.AddRange(emailAddresses);
            return clone;
        }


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
