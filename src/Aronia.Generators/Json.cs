using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Aronia.Generators;

/// <summary>
/// A tiny ordered JSON tree and writer. The manifest must be byte-for-byte deterministic, so the generator writes it
/// itself instead of loading a JSON library into the compiler. A starting content's JSON text is read with
/// <see cref="JsonReader"/> into the same tree.
/// </summary>
internal abstract class JNode
{
    public abstract void Write(StringBuilder sb, int indent);

    public string Render()
    {
        var sb = new StringBuilder();
        Write(sb, 0);
        sb.Append('\n');
        return sb.ToString();
    }

    protected static void Indent(StringBuilder sb, int indent) => sb.Append(' ', indent * 2);
}

internal sealed class JObject : JNode
{
    private readonly List<KeyValuePair<string, JNode>> _properties = [];

    public IReadOnlyList<KeyValuePair<string, JNode>> Properties => _properties;

    public bool Contains(string key) => _properties.Exists(p => p.Key == key);

    public bool Remove(string key) => _properties.RemoveAll(p => p.Key == key) > 0;

    public bool TryGet(string key, out JNode? value)
    {
        foreach (var property in _properties)
        {
            if (property.Key == key)
            {
                value = property.Value;
                return true;
            }
        }
        value = null;
        return false;
    }

    public JObject Add(string key, JNode value)
    {
        _properties.Add(new KeyValuePair<string, JNode>(key, value));
        return this;
    }

    public JObject Add(string key, string? value) => Add(key, value is null ? JNull.Instance : new JString(value));

    public JObject Add(string key, bool value) => Add(key, new JBool(value));

    public bool IsEmpty => _properties.Count == 0;

    public override void Write(StringBuilder sb, int indent)
    {
        if (_properties.Count == 0)
        {
            sb.Append("{}");
            return;
        }
        sb.Append("{\n");
        for (var i = 0; i < _properties.Count; i++)
        {
            Indent(sb, indent + 1);
            JString.WriteString(sb, _properties[i].Key);
            sb.Append(": ");
            _properties[i].Value.Write(sb, indent + 1);
            if (i < _properties.Count - 1)
            {
                sb.Append(',');
            }
            sb.Append('\n');
        }
        Indent(sb, indent);
        sb.Append('}');
    }
}

internal sealed class JArray(IEnumerable<JNode> items) : JNode
{
    private readonly List<JNode> _items = [.. items];

    public IReadOnlyList<JNode> Items => _items;

    public int Count => _items.Count;

    public JNode this[int index] => _items[index];

    public override void Write(StringBuilder sb, int indent)
    {
        if (_items.Count == 0)
        {
            sb.Append("[]");
            return;
        }
        var scalars = _items.TrueForAll(i => i is not JObject and not JArray);
        if (scalars)
        {
            // Lists of scalars stay on one line: ["parent", "slug"].
            sb.Append('[');
            for (var i = 0; i < _items.Count; i++)
            {
                if (i > 0)
                {
                    sb.Append(", ");
                }
                _items[i].Write(sb, indent);
            }
            sb.Append(']');
            return;
        }
        sb.Append("[\n");
        for (var i = 0; i < _items.Count; i++)
        {
            Indent(sb, indent + 1);
            _items[i].Write(sb, indent + 1);
            if (i < _items.Count - 1)
            {
                sb.Append(',');
            }
            sb.Append('\n');
        }
        Indent(sb, indent);
        sb.Append(']');
    }
}

internal sealed class JString(string value) : JNode
{
    public string Value { get; } = value;

    public override void Write(StringBuilder sb, int indent) => WriteString(sb, Value);

    public static void WriteString(StringBuilder sb, string value)
    {
        sb.Append('"');
        foreach (var c in value)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20 || c == '<' || c == '>' || c == '&' || c > 0x7e)
                    {
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    break;
            }
        }
        sb.Append('"');
    }
}

internal sealed class JNumber(string raw) : JNode
{
    public string Raw { get; } = raw;

    public double AsDouble => double.Parse(Raw, NumberStyles.Float, CultureInfo.InvariantCulture);

    public static JNumber From(long value) => new(value.ToString(CultureInfo.InvariantCulture));

    public static JNumber From(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }
        return new JNumber(value.ToString("R", CultureInfo.InvariantCulture));
    }

    public override void Write(StringBuilder sb, int indent) => sb.Append(Raw);
}

internal sealed class JBool(bool value) : JNode
{
    public bool Value { get; } = value;

    public override void Write(StringBuilder sb, int indent) => sb.Append(Value ? "true" : "false");
}

internal sealed class JNull : JNode
{
    public static readonly JNull Instance = new();

    public override void Write(StringBuilder sb, int indent) => sb.Append("null");
}

/// <summary>A strict JSON reader into <see cref="JNode"/> for the manifest generator (the model's starting content).</summary>
internal sealed class JsonReader
{
    private const int MaxDepth = 128;
    private readonly string _text;
    private int _at;

    private JsonReader(string text) => _text = text;

    public static JNode Parse(string text)
    {
        var reader = new JsonReader(text);
        var value = reader.ReadValue(0);
        reader.SkipSpace();
        if (reader._at != text.Length)
        {
            throw new FormatException($"has text after the JSON value at character {reader._at + 1}");
        }
        return value;
    }

    private void SkipSpace()
    {
        while (_at < _text.Length && _text[_at] is ' ' or '\t' or '\r' or '\n')
        {
            _at++;
        }
    }

    private JNode ReadValue(int depth)
    {
        if (depth > MaxDepth)
        {
            throw new FormatException($"nests more than {MaxDepth} levels deep");
        }
        SkipSpace();
        if (_at >= _text.Length)
        {
            throw new FormatException("ends before a JSON value");
        }
        return _text[_at] switch
        {
            '{' => ReadObject(depth),
            '[' => ReadArray(depth),
            '"' => new JString(ReadString()),
            't' => ReadLiteral("true", new JBool(true)),
            'f' => ReadLiteral("false", new JBool(false)),
            'n' => ReadLiteral("null", JNull.Instance),
            '-' or >= '0' and <= '9' => ReadNumber(),
            var c => throw new FormatException($"has an unexpected character '{c}' at character {_at + 1}"),
        };
    }

    private JNode ReadLiteral(string literal, JNode value)
    {
        if (_at + literal.Length > _text.Length || string.CompareOrdinal(_text, _at, literal, 0, literal.Length) != 0)
        {
            throw new FormatException($"has an unexpected value at character {_at + 1}");
        }
        _at += literal.Length;
        return value;
    }

    private JObject ReadObject(int depth)
    {
        _at++;
        var result = new JObject();
        SkipSpace();
        if (_at < _text.Length && _text[_at] == '}')
        {
            _at++;
            return result;
        }
        while (true)
        {
            SkipSpace();
            if (_at >= _text.Length || _text[_at] != '"')
            {
                throw new FormatException($"expects a property name at character {_at + 1}");
            }
            var key = ReadString();
            if (result.Contains(key))
            {
                throw new FormatException($"has the property '{key}' more than once");
            }
            SkipSpace();
            if (_at >= _text.Length || _text[_at] != ':')
            {
                throw new FormatException($"expects ':' after '{key}' at character {_at + 1}");
            }
            _at++;
            result.Add(key, ReadValue(depth + 1));
            SkipSpace();
            if (_at < _text.Length && _text[_at] == ',')
            {
                _at++;
                continue;
            }
            if (_at < _text.Length && _text[_at] == '}')
            {
                _at++;
                return result;
            }
            throw new FormatException($"expects ',' or '}}' at character {_at + 1}");
        }
    }

    private JArray ReadArray(int depth)
    {
        _at++;
        var items = new List<JNode>();
        SkipSpace();
        if (_at < _text.Length && _text[_at] == ']')
        {
            _at++;
            return new JArray(items);
        }
        while (true)
        {
            items.Add(ReadValue(depth + 1));
            SkipSpace();
            if (_at < _text.Length && _text[_at] == ',')
            {
                _at++;
                continue;
            }
            if (_at < _text.Length && _text[_at] == ']')
            {
                _at++;
                return new JArray(items);
            }
            throw new FormatException($"expects ',' or ']' at character {_at + 1}");
        }
    }

    private string ReadString()
    {
        _at++;
        var sb = new StringBuilder();
        while (_at < _text.Length)
        {
            var c = _text[_at++];
            if (c == '"')
            {
                return sb.ToString();
            }
            if (c < 0x20)
            {
                throw new FormatException($"has a control character in a string at character {_at}");
            }
            if (c != '\\')
            {
                sb.Append(c);
                continue;
            }
            if (_at >= _text.Length)
            {
                throw new FormatException("ends inside an escape");
            }
            var escaped = _text[_at++];
            switch (escaped)
            {
                case '"': sb.Append('"'); break;
                case '\\': sb.Append('\\'); break;
                case '/': sb.Append('/'); break;
                case 'b': sb.Append('\b'); break;
                case 'f': sb.Append('\f'); break;
                case 'n': sb.Append('\n'); break;
                case 'r': sb.Append('\r'); break;
                case 't': sb.Append('\t'); break;
                case 'u':
                    if (_at + 4 > _text.Length || !int.TryParse(_text.Substring(_at, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                    {
                        throw new FormatException($"has an invalid \\u escape at character {_at}");
                    }
                    sb.Append((char)code);
                    _at += 4;
                    break;
                default:
                    throw new FormatException($"has an invalid escape '\\{escaped}' at character {_at}");
            }
        }
        throw new FormatException("ends inside a string");
    }

    private JNumber ReadNumber()
    {
        var start = _at;
        if (_text[_at] == '-')
        {
            _at++;
        }
        if (_at >= _text.Length || !char.IsDigit(_text[_at]))
        {
            throw new FormatException($"has an invalid number at character {start + 1}");
        }
        if (_text[_at] == '0')
        {
            _at++;
        }
        else
        {
            while (_at < _text.Length && char.IsDigit(_text[_at]))
            {
                _at++;
            }
        }
        if (_at < _text.Length && _text[_at] == '.')
        {
            _at++;
            if (_at >= _text.Length || !char.IsDigit(_text[_at]))
            {
                throw new FormatException($"has an invalid number at character {start + 1}");
            }
            while (_at < _text.Length && char.IsDigit(_text[_at]))
            {
                _at++;
            }
        }
        if (_at < _text.Length && _text[_at] is 'e' or 'E')
        {
            _at++;
            if (_at < _text.Length && _text[_at] is '+' or '-')
            {
                _at++;
            }
            if (_at >= _text.Length || !char.IsDigit(_text[_at]))
            {
                throw new FormatException($"has an invalid number at character {start + 1}");
            }
            while (_at < _text.Length && char.IsDigit(_text[_at]))
            {
                _at++;
            }
        }
        return new JNumber(_text.Substring(start, _at - start));
    }
}
