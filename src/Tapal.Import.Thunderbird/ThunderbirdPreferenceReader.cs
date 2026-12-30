using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Tapal.Import.Thunderbird;

/// <summary>Bounded Mozilla user-pref literal grammar. No JavaScript execution or syntax-error recovery.</summary>
internal sealed class ThunderbirdPreferenceReader(byte[] source, int length, int maximumPreferences, CancellationToken cancellationToken)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private int position;
    private readonly byte[] scratch = new byte[length];

    internal Dictionary<string, ThunderbirdPreference> Read()
    {
        var result = new Dictionary<string, ThunderbirdPreference>(StringComparer.Ordinal);
        try
        {
            var count = 0;
            Skip();
            while (position < length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++count > maximumPreferences) throw new InvalidDataException("Preference count limit exceeded.");
                Word("user_pref"); Token('(');
                var name = ReadString(); Token(','); Skip();
                ThunderbirdPreferenceKind kind;
                string value;
                if (Peek() is (byte)'\'' or (byte)'"') { kind = ThunderbirdPreferenceKind.String; value = ReadString(decode: Relevant(name)); }
                else if (Peek() is (byte)'t' or (byte)'f')
                {
                    kind = ThunderbirdPreferenceKind.Boolean;
                    value = Peek() == 't' ? "true" : "false"; Word(value);
                }
                else
                {
                    kind = ThunderbirdPreferenceKind.Integer;
                    var sign = "";
                    if (Peek() is (byte)'+' or (byte)'-') { sign = ((char)source[position++]).ToString(); Skip(); }
                    var start = position;
                    while (Peek() is >= (byte)'0' and <= (byte)'9') { cancellationToken.ThrowIfCancellationRequested(); position++; }
                    if (!int.TryParse(sign + Encoding.ASCII.GetString(source, start, position - start), NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out var number)) throw Error("Invalid preference integer.");
                    value = number.ToString(CultureInfo.InvariantCulture);
                }
                Token(')'); Token(';');
                // Retain only discovery configuration, avoiding unrelated account secrets.
                if (Relevant(name))
                {
                    var ambiguous = result.TryGetValue(name, out var earlier) &&
                        (earlier.IsAmbiguous || earlier.Kind != kind ||
                         !string.Equals(earlier.Value, value, StringComparison.Ordinal));
                    result[name] = new(name, kind, value) { IsAmbiguous = ambiguous };
                }
                Skip();
            }
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(scratch); }
    }

    private static bool Relevant(string name) => name is "mail.accountmanager.accounts" or "mail.accountmanager.localfoldersserver" ||
        (name.StartsWith("mail.account.", StringComparison.Ordinal) && name.EndsWith(".server", StringComparison.Ordinal)) ||
        (name.StartsWith("mail.server.", StringComparison.Ordinal) &&
         (name.EndsWith(".directory", StringComparison.Ordinal) || name.EndsWith(".directory-rel", StringComparison.Ordinal) ||
          name.EndsWith(".storeContractID", StringComparison.Ordinal) || name.EndsWith(".type", StringComparison.Ordinal) ||
          name.EndsWith(".hostname", StringComparison.Ordinal) || name.EndsWith(".userName", StringComparison.Ordinal) ||
          name.EndsWith(".port", StringComparison.Ordinal)));

    private string ReadString(bool decode = true)
    {
        Skip(); var quote = Peek();
        if (quote != '\'' && quote != '"') throw Error("Expected preference string.");
        position++; var written = 0;
        while (position < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var value = source[position++];
            if (value == quote) return decode ? StrictUtf8.GetString(scratch, 0, written) : string.Empty;
            if (value == 0) throw Error("NUL in preference string.");
            if (value != '\\') { scratch[written++] = value; continue; }
            if (position == length) throw Error("Truncated string escape.");
            value = source[position++];
            switch (value)
            {
                case (byte)'"': case (byte)'\'': case (byte)'\\': scratch[written++] = value; break;
                case (byte)'n': scratch[written++] = (byte)'\n'; break;
                case (byte)'r': scratch[written++] = (byte)'\r'; break;
                case (byte)'x':
                    var octet = Hex(2); if (octet == 0) throw Error("NUL string escape.");
                    scratch[written++] = (byte)octet; break;
                case (byte)'u':
                    var code = Hex(4);
                    if (code == 0 || code is >= 0xdc00 and <= 0xdfff) throw Error("Invalid Unicode escape.");
                    if (code is >= 0xd800 and <= 0xdbff)
                    {
                        if (position + 2 > length || source[position++] != '\\' || source[position++] != 'u')
                            throw Error("Missing low surrogate.");
                        var low = Hex(4);
                        if (low is < 0xdc00 or > 0xdfff) throw Error("Invalid low surrogate.");
                        code = 0x10000 + ((code - 0xd800) << 10) + low - 0xdc00;
                    }
                    written += new Rune(code).EncodeToUtf8(scratch.AsSpan(written)); break;
                default: throw Error("Unsupported preference escape.");
            }
        }
        throw Error("Unterminated preference string.");
    }
    private int Hex(int digits)
    {
        var value = 0;
        for (var index = 0; index < digits; index++)
        {
            if (position == length) throw Error("Truncated hexadecimal escape.");
            var ch = source[position++];
            var n = ch is >= (byte)'0' and <= (byte)'9' ? ch - '0' :
                ch is >= (byte)'a' and <= (byte)'f' ? ch - 'a' + 10 :
                ch is >= (byte)'A' and <= (byte)'F' ? ch - 'A' + 10 : -1;
            if (n < 0) throw Error("Invalid hexadecimal escape.");
            value = value * 16 + n;
        }
        return value;
    }
    private byte Peek() => position < length ? source[position] : (byte)0;
    private void Word(string word)
    {
        Skip();
        foreach (var character in word)
            if (position == length || source[position++] != character) throw Error("Unsupported preference syntax.");
    }
    private void Token(char token) { Skip(); if (position == length || source[position++] != token) throw Error("Malformed preference statement."); }
    private void Skip()
    {
        while (position < length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ch = source[position];
            if (ch is 9 or 10 or 11 or 12 or 13 or 32) { position++; continue; }
            if (ch == '#' || (ch == '/' && position + 1 < length && source[position + 1] == '/'))
            { while (position < length && source[position] is not (10 or 13)) { cancellationToken.ThrowIfCancellationRequested(); position++; } continue; }
            if (ch == '/' && position + 1 < length && source[position + 1] == '*')
            {
                position += 2;
                while (position + 1 < length && !(source[position] == '*' && source[position + 1] == '/'))
                { cancellationToken.ThrowIfCancellationRequested(); position++; }
                if (position + 1 == length || position == length) throw Error("Unterminated preference comment.");
                position += 2; continue;
            }
            break;
        }
    }
    private FormatException Error(string reason) => new($"{reason} At preference byte {position}.");
}
