using System.Buffers.Binary;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Aronia.Media;

namespace Aronia.Media.NetVips;

/// <summary>
/// What stays of an image's metadata when its coordinates go: who made it, who owns it and what it shows. Each block is read, and a
/// new one is written that holds these and nothing else, so what isn't named here can't come along. A block that can't be read,
/// or whose texts hold coordinates themselves, is left out.
/// </summary>
internal static class CreditMetadata
{
    /// <summary>The longest block written: it must fit in one segment of a JPEG.</summary>
    private const int MaxLength = 60_000;

    private const int MaxSource = 4 * 1024 * 1024;

    /// <summary>EXIF's ImageDescription, Artist and Copyright, as they were written.</summary>
    public static byte[]? Exif(byte[]? source)
    {
        var kept = new List<(ushort Tag, byte[] Value)>();
        ReadOnlySpan<byte> tiff = source;
        tiff = tiff.StartsWith("Exif\0\0"u8) ? tiff[6..] : tiff;
        var little = tiff.StartsWith("II*\0"u8);
        if (tiff.Length < 10 || (!little && !tiff.StartsWith("MM\0*"u8)))
        {
            return null;
        }
        var folder = U32(tiff[4..], little);
        if (folder < 8 || folder + 2 > tiff.Length)
        {
            return null;
        }
        var count = U16(tiff[(int)folder..], little);
        for (var i = 0; i < count; i++)
        {
            var at = folder + 2 + (12L * i);
            if (at + 12 > tiff.Length)
            {
                return null;
            }
            var field = tiff.Slice((int)at, 12);
            var tag = (ushort)U16(field, little);
            // Text (type 2), here or, past four bytes, elsewhere in the block.
            if (tag is not (0x010E or 0x013B or 0x8298) || U16(field[2..], little) != 2 || kept.Exists(k => k.Tag == tag))
            {
                continue;
            }
            var length = U32(field[4..], little);
            var from = length <= 4 ? at + 8 : U32(field[8..], little);
            if (length > MaxLength || from + length > tiff.Length)
            {
                return null;
            }
            var value = tiff.Slice((int)from, (int)length).TrimEnd((byte)0);
            if (value.IndexOfAnyExcept(" \0"u8) >= 0)
            {
                kept.Add((tag, value.ToArray()));
            }
        }
        if (kept.Count == 0)
        {
            return null;
        }
        kept.Sort((a, b) => a.Tag.CompareTo(b.Tag));
        using var block = new MemoryStream();
        block.Write("Exif\0\0MM\0*\0\0\0\u0008"u8);
        Write16(block, kept.Count);
        var next = 8 + 2 + (12 * kept.Count) + 4;
        foreach (var (tag, value) in kept)
        {
            Write16(block, tag);
            Write16(block, 2);
            Write32(block, value.Length + 1);
            if (value.Length < 4)
            {
                block.Write(value);
                block.Write(new byte[4 - value.Length]);
            }
            else
            {
                Write32(block, next);
                next += (value.Length + 2) & ~1;
            }
        }
        Write32(block, 0);
        foreach (var (_, value) in kept.Where(k => k.Value.Length >= 4))
        {
            block.Write(value);
            block.Write(new byte[((value.Length + 2) & ~1) - value.Length]);
        }
        return Checked(block.ToArray());
    }

    private static readonly XNamespace Rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace Photoshop = "http://ns.adobe.com/photoshop/1.0/";

    /// <summary>XMP's dc:creator, dc:rights, dc:description and photoshop:Credit, the texts in every language.</summary>
    public static byte[]? Xmp(byte[]? source)
    {
        if (source is null || source.Length > MaxSource)
        {
            return null;
        }
        var kept = new List<XElement>();
        try
        {
            // Without the zeros some files pad it with, but for the one that ends a UTF-16 text.
            var end = source.AsSpan().TrimEnd((byte)0).Length;
            end += end % 2 == 1 && end < source.Length && source.AsSpan(0, Math.Min(4, end)).Contains((byte)0) ? 1 : 0;
            using var reader = XmlReader.Create(new MemoryStream(source, 0, end), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var described = false;
            var more = reader.Read();
            while (more)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Depth <= 4)
                {
                    // Properties are the attributes and the children of rdf:RDF's own descriptions, not of what lies in a property.
                    described |= reader.LocalName == "RDF" && reader.NamespaceURI == Rdf.NamespaceName;
                    if (described && reader.LocalName == "Description" && reader.NamespaceURI == Rdf.NamespaceName)
                    {
                        Description(reader, kept);
                        more = !reader.EOF;
                        continue;
                    }
                }
                more = reader.Read();
            }
        }
        catch (Exception ex) when (ex is XmlException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
        if (kept.Count == 0)
        {
            return null;
        }
        XNamespace meta = "adobe:ns:meta/";
        var document = new XElement(meta + "xmpmeta", new XAttribute(XNamespace.Xmlns + "x", meta),
            new XElement(Rdf + "RDF", new XAttribute(XNamespace.Xmlns + "rdf", Rdf),
                new XElement(Rdf + "Description", new XAttribute(XNamespace.Xmlns + "dc", Dc), new XAttribute(XNamespace.Xmlns + "photoshop", Photoshop), new XAttribute(Rdf + "about", ""), kept)));
        return Checked(Encoding.UTF8.GetBytes($"<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>{document.ToString(SaveOptions.DisableFormatting)}<?xpacket end=\"w\"?>"));
    }

    private static void Description(XmlReader reader, List<XElement> kept)
    {
        for (var i = 0; i < reader.AttributeCount; i++)
        {
            reader.MoveToAttribute(i);
            Add(kept, reader.NamespaceURI, reader.LocalName, [(null, reader.Value)]);
        }
        reader.MoveToElement();
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return;
        }
        var depth = reader.Depth;
        reader.Read();
        while (!reader.EOF && reader.Depth > depth)
        {
            if (reader.NodeType == XmlNodeType.Element && Kind(reader.NamespaceURI, reader.LocalName) is not null)
            {
                Add(kept, reader.NamespaceURI, reader.LocalName, Texts(reader));
            }
            else if (reader.NodeType == XmlNodeType.Element)
            {
                reader.Skip();
            }
            else
            {
                reader.Read();
            }
        }
        reader.Read();
    }

    /// <summary>A property's text, or its items' with their language; the reader ends after the property.</summary>
    private static List<(string? Language, string Text)> Texts(XmlReader reader)
    {
        var texts = new List<(string?, string)>();
        if (reader.IsEmptyElement)
        {
            reader.Read();
            return texts;
        }
        var depth = reader.Depth;
        string? language = null;
        reader.Read();
        while (!reader.EOF && reader.Depth > depth)
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                language = reader.XmlLang is { Length: > 0 } lang ? lang : null;
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
            {
                texts.Add((language, reader.Value));
            }
            reader.Read();
        }
        reader.Read();
        return texts;
    }

    /// <summary>How a kept property is written: an ordered list, a text per language, or a text; null for one that isn't kept.</summary>
    private static string? Kind(string space, string name) =>
        space == Dc.NamespaceName ? name switch { "creator" => "Seq", "rights" or "description" => "Alt", _ => null }
            : space == Photoshop.NamespaceName && name == "Credit" ? "" : null;

    private static void Add(List<XElement> kept, string space, string name, List<(string? Language, string Text)> texts)
    {
        XNamespace of = space;
        texts = [.. texts.Where(t => !string.IsNullOrWhiteSpace(t.Text))];
        if (Kind(space, name) is not { } kind || texts.Count == 0 || kept.Exists(k => k.Name == of + name))
        {
            return;
        }
        kept.Add(kind.Length == 0 ? new XElement(of + name, texts[0].Text)
            : new XElement(of + name, new XElement(Rdf + kind, texts.Select(t =>
                new XElement(Rdf + "li", kind == "Alt" ? new XAttribute(XNamespace.Xml + "lang", t.Language ?? "x-default") : null, t.Text)))));
    }

    /// <summary>IPTC's by-line, credit, copyright notice and caption in a Photoshop resource, with the character set they are written in.</summary>
    public static byte[]? Iptc(byte[]? source)
    {
        ReadOnlySpan<byte> data = source;
        if (!data.StartsWith("Photoshop 3.0\0"u8))
        {
            return null;
        }
        data = data[14..];
        using var records = new MemoryStream();
        var texts = 0;
        while (data.Length >= 12 && data.StartsWith("8BIM"u8))
        {
            // A resource: its number, its name (its length, padded to an even size), its size, and its bytes, padded too.
            var number = U16(data[4..], little: false);
            var head = 6 + ((data[6] + 2) & ~1);
            if (head + 4 > data.Length)
            {
                return null;
            }
            var size = U32(data[head..], little: false);
            if (head + 4 + size > data.Length)
            {
                return null;
            }
            if (number == 0x0404)
            {
                var rest = data.Slice(head + 4, (int)size);
                while (rest.Length >= 5 && rest[0] == 0x1C)
                {
                    var length = 5 + U16(rest[3..], little: false);
                    if (length > rest.Length)
                    {
                        // Cut off, or longer than an ordinary record may be.
                        return null;
                    }
                    var text = rest[1] == 2 && rest[2] is 80 or 110 or 116 or 120;
                    if (text || (rest[1] == 1 && rest[2] == 90 && length <= 5 + 32))
                    {
                        records.Write(rest[..length]);
                        texts += text ? 1 : 0;
                    }
                    rest = rest[length..];
                }
            }
            data = data[(int)Math.Min(data.Length, head + 4 + ((size + 1) & ~1L))..];
        }
        if (texts == 0)
        {
            return null;
        }
        using var block = new MemoryStream();
        block.Write("Photoshop 3.0\08BIM\u0004\u0004\0\0"u8);
        Write32(block, (int)records.Length);
        records.WriteTo(block);
        if (records.Length % 2 == 1)
        {
            block.WriteByte(0);
        }
        return Checked(block.ToArray());
    }

    private static byte[]? Checked(byte[] block) => block.Length > MaxLength || LocationMetadata.IsIn(block) ? null : block;

    private static int U16(ReadOnlySpan<byte> data, bool little) => little ? BinaryPrimitives.ReadUInt16LittleEndian(data) : BinaryPrimitives.ReadUInt16BigEndian(data);

    private static long U32(ReadOnlySpan<byte> data, bool little) => little ? BinaryPrimitives.ReadUInt32LittleEndian(data) : BinaryPrimitives.ReadUInt32BigEndian(data);

    private static void Write16(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)value);
        stream.Write(bytes);
    }

    private static void Write32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
