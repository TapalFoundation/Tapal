using System.Xml;
using System.Xml.Linq;

namespace Tapal.Import.AppleMail;

internal static class AppleMailPlistXml
{
    private static XmlReaderSettings Settings(AppleMailPlistReadLimits limits) => new()
    {
        // Apple emits an external DOCTYPE in ordinary XML plists. Ignore the
        // declaration without loading any DTD or expanding custom entities.
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
        MaxCharactersInDocument = limits.MaximumXmlCharacters,
        MaxCharactersFromEntities = limits.MaximumXmlCharacters,
        IgnoreWhitespace = false,
        CloseInput = false
    };

    internal static XDocument ReadDocument(Stream snapshot, AppleMailPlistReadLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var position = snapshot.Position;
        using (var scan = XmlReader.Create(snapshot, Settings(limits))) Validate(scan, limits, cancellationToken);
        snapshot.Position = position;
        cancellationToken.ThrowIfCancellationRequested();
        using var reader = XmlReader.Create(snapshot, Settings(limits));
        using var cancellable = new CancellationReader(reader, cancellationToken);
        var result = XDocument.Load(cancellable, LoadOptions.PreserveWhitespace);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    internal static XDocument ReadDocument(string text, AppleMailPlistReadLimits limits, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (text.Length > limits.MaximumXmlCharacters) throw new InvalidDataException("Apple plist XML character limit exceeded.");
        using (var input = new StringReader(text))
        using (var scan = XmlReader.Create(input, Settings(limits))) Validate(scan, limits, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using var secondInput = new StringReader(text);
        using var reader = XmlReader.Create(secondInput, Settings(limits));
        using var cancellable = new CancellationReader(reader, cancellationToken);
        var result = XDocument.Load(cancellable, LoadOptions.PreserveWhitespace);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static void Validate(XmlReader reader, AppleMailPlistReadLimits limits, CancellationToken cancellationToken)
    {
        var nodes = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!reader.Read()) break;
            cancellationToken.ThrowIfCancellationRequested();
            if (++nodes > limits.MaximumNodes) throw new InvalidDataException("Apple plist XML node limit exceeded.");
            if (reader.Depth > limits.MaximumDepth) throw new InvalidDataException("Apple plist XML depth limit exceeded.");
            if (reader.Name.Length > limits.MaximumFieldCharacters || reader.Value.Length > limits.MaximumFieldCharacters)
                throw new InvalidDataException("Apple plist XML field limit exceeded.");
            if (reader.HasAttributes)
            {
                while (reader.MoveToNextAttribute())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (++nodes > limits.MaximumNodes) throw new InvalidDataException("Apple plist XML node limit exceeded.");
                    if (reader.Name.Length > limits.MaximumFieldCharacters || reader.Value.Length > limits.MaximumFieldCharacters)
                        throw new InvalidDataException("Apple plist XML attribute limit exceeded.");
                }
                reader.MoveToElement();
            }
        }
    }

    private sealed class CancellationReader(XmlReader inner, CancellationToken cancellationToken) : XmlReader
    {
        public override bool Read()
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = inner.Read();
            cancellationToken.ThrowIfCancellationRequested();
            return result;
        }
        public override int AttributeCount => inner.AttributeCount;
        public override string BaseURI => inner.BaseURI;
        public override int Depth => inner.Depth;
        public override bool EOF => inner.EOF;
        public override bool HasValue => inner.HasValue;
        public override bool IsEmptyElement => inner.IsEmptyElement;
        public override string LocalName => inner.LocalName;
        public override XmlNameTable NameTable => inner.NameTable;
        public override string NamespaceURI => inner.NamespaceURI;
        public override XmlNodeType NodeType => inner.NodeType;
        public override string Prefix => inner.Prefix;
        public override ReadState ReadState => inner.ReadState;
        public override string Value => inner.Value;
        public override XmlReaderSettings? Settings => inner.Settings;
        public override string GetAttribute(int index) => inner.GetAttribute(index);
        public override string? GetAttribute(string name) => inner.GetAttribute(name);
        public override string? GetAttribute(string name, string? namespaceUri) => inner.GetAttribute(name, namespaceUri);
        public override string? LookupNamespace(string prefix) => inner.LookupNamespace(prefix);
        public override bool MoveToAttribute(string name) => inner.MoveToAttribute(name);
        public override bool MoveToAttribute(string name, string? namespaceUri) => inner.MoveToAttribute(name, namespaceUri);
        public override bool MoveToFirstAttribute() => inner.MoveToFirstAttribute();
        public override bool MoveToNextAttribute() => inner.MoveToNextAttribute();
        public override bool MoveToElement() => inner.MoveToElement();
        public override bool ReadAttributeValue() => inner.ReadAttributeValue();
        public override void ResolveEntity() => inner.ResolveEntity();
        public override void Close() => inner.Close();
    }

}
