using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Aronia.Generators;

/// <summary>
/// A tiny ordered JSON tree and writer. The manifest must be byte-for-byte deterministic, so the generator writes it
/// itself instead of loading a JSON library into the compiler.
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
    public override void Write(StringBuilder sb, int indent) => WriteString(sb, value);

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
    public static JNumber From(long value) => new(value.ToString(CultureInfo.InvariantCulture));

    public static JNumber From(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }
        return new JNumber(value.ToString("R", CultureInfo.InvariantCulture));
    }

    public override void Write(StringBuilder sb, int indent) => sb.Append(raw);
}

internal sealed class JBool(bool value) : JNode
{
    public override void Write(StringBuilder sb, int indent) => sb.Append(value ? "true" : "false");
}

internal sealed class JNull : JNode
{
    public static readonly JNull Instance = new();

    public override void Write(StringBuilder sb, int indent) => sb.Append("null");
}
