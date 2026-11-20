using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SeaOfStarsOnline.Scripted;

/// <summary>
/// Small strict JSON reader for scenario files. The plugin runs inside IL2CPP where
/// System.Text.Json is not part of the runtime, and a scenario file is a few hundred bytes, so a
/// hand-written recursive-descent parser is cheaper than a dependency. It is deliberately strict:
/// comments, trailing commas, unquoted keys and leading zeros are errors, so a typo in a scenario
/// fails loudly instead of being silently ignored. No Unity or BepInEx types are referenced, which
/// is what lets the unit tests compile this file on its own.
/// </summary>
internal abstract class JsonValue
{
    public abstract string Kind { get; }
}

internal sealed class JsonObject : JsonValue
{
    private readonly Dictionary<string, JsonValue> _members = new(StringComparer.Ordinal);
    private readonly List<string> _order = new();

    public override string Kind => "object";
    public int Count => _order.Count;
    public IReadOnlyList<string> Keys => _order;

    public void Add(string key, JsonValue value)
    {
        if (!_members.ContainsKey(key)) _order.Add(key);
        _members[key] = value;
    }

    public bool Contains(string key) => _members.ContainsKey(key);

    public JsonValue? Get(string key) => _members.TryGetValue(key, out var value) ? value : null;
}

internal sealed class JsonArray : JsonValue
{
    private readonly List<JsonValue> _items = new();

    public override string Kind => "array";
    public int Count => _items.Count;
    public JsonValue this[int index] => _items[index];

    public void Add(JsonValue value) => _items.Add(value);
}

internal sealed class JsonString : JsonValue
{
    public JsonString(string value) => Value = value;

    public override string Kind => "string";
    public string Value { get; }
}

internal sealed class JsonNumber : JsonValue
{
    public JsonNumber(double value, string text)
    {
        Value = value;
        Text = text;
    }

    public override string Kind => "number";
    public double Value { get; }
    public string Text { get; }
}

internal sealed class JsonBool : JsonValue
{
    public JsonBool(bool value) => Value = value;

    public override string Kind => "boolean";
    public bool Value { get; }
}

internal sealed class JsonNull : JsonValue
{
    public override string Kind => "null";
}

internal sealed class JsonException : Exception
{
    public JsonException(string message, int offset)
        : base($"{message} (offset {offset})") => Offset = offset;

    public int Offset { get; }
}

internal static class Json
{
    public static JsonValue Parse(string text)
    {
        if (text is null) throw new ArgumentNullException(nameof(text));
        var parser = new Parser(text);
        var value = parser.ParseValue(0);
        parser.SkipWhitespace();
        if (!parser.AtEnd)
            throw parser.Error("unexpected content after the top-level value");
        return value;
    }

    private sealed class Parser
    {
        private const int MaxDepth = 64;
        private readonly string _text;
        private int _pos;

        public Parser(string text) => _text = text;

        public bool AtEnd => _pos >= _text.Length;

        public JsonException Error(string message)
        {
            var line = 1;
            var column = 1;
            var end = Math.Min(_pos, _text.Length);
            for (var i = 0; i < end; i++)
            {
                if (_text[i] == '\n')
                {
                    line++;
                    column = 1;
                }
                else
                {
                    column++;
                }
            }

            return new JsonException($"{message} (line {line}, column {column})", _pos);
        }

        public void SkipWhitespace()
        {
            while (_pos < _text.Length)
            {
                var c = _text[_pos];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') _pos++;
                else break;
            }
        }

        public JsonValue ParseValue(int depth)
        {
            if (depth > MaxDepth) throw Error($"nesting deeper than {MaxDepth} levels");
            SkipWhitespace();
            if (AtEnd) throw Error("unexpected end of input where a value was expected");

            var c = _text[_pos];
            switch (c)
            {
                case '{': return ParseObject(depth);
                case '[': return ParseArray(depth);
                case '"': return new JsonString(ParseString());
                case 't': Expect("true"); return new JsonBool(true);
                case 'f': Expect("false"); return new JsonBool(false);
                case 'n': Expect("null"); return new JsonNull();
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                    throw Error($"unexpected character '{c}' where a value was expected");
            }
        }

        private JsonObject ParseObject(int depth)
        {
            var result = new JsonObject();
            _pos++; // '{'
            SkipWhitespace();
            if (!AtEnd && _text[_pos] == '}')
            {
                _pos++;
                return result;
            }

            while (true)
            {
                SkipWhitespace();
                if (AtEnd) throw Error("unexpected end of input inside an object");
                if (_text[_pos] != '"') throw Error("object keys must be double-quoted strings");
                var key = ParseString();

                SkipWhitespace();
                if (AtEnd || _text[_pos] != ':') throw Error($"expected ':' after object key \"{key}\"");
                _pos++;

                var value = ParseValue(depth + 1);
                result.Add(key, value);

                SkipWhitespace();
                if (AtEnd) throw Error("unexpected end of input inside an object");
                if (_text[_pos] == ',')
                {
                    _pos++;
                    SkipWhitespace();
                    if (!AtEnd && _text[_pos] == '}') throw Error("trailing comma in object");
                    continue;
                }

                if (_text[_pos] == '}')
                {
                    _pos++;
                    return result;
                }

                throw Error("expected ',' or '}' in object");
            }
        }

        private JsonArray ParseArray(int depth)
        {
            var result = new JsonArray();
            _pos++; // '['
            SkipWhitespace();
            if (!AtEnd && _text[_pos] == ']')
            {
                _pos++;
                return result;
            }

            while (true)
            {
                var value = ParseValue(depth + 1);
                result.Add(value);

                SkipWhitespace();
                if (AtEnd) throw Error("unexpected end of input inside an array");
                if (_text[_pos] == ',')
                {
                    _pos++;
                    SkipWhitespace();
                    if (!AtEnd && _text[_pos] == ']') throw Error("trailing comma in array");
                    continue;
                }

                if (_text[_pos] == ']')
                {
                    _pos++;
                    return result;
                }

                throw Error("expected ',' or ']' in array");
            }
        }

        private string ParseString()
        {
            _pos++; // opening quote
            var builder = new StringBuilder();
            while (true)
            {
                if (AtEnd) throw Error("unterminated string");
                var c = _text[_pos++];
                if (c == '"') return builder.ToString();
                if (c == '\\')
                {
                    if (AtEnd) throw Error("unterminated escape sequence");
                    var escape = _text[_pos++];
                    switch (escape)
                    {
                        case '"': builder.Append('"'); break;
                        case '\\': builder.Append('\\'); break;
                        case '/': builder.Append('/'); break;
                        case 'b': builder.Append('\b'); break;
                        case 'f': builder.Append('\f'); break;
                        case 'n': builder.Append('\n'); break;
                        case 'r': builder.Append('\r'); break;
                        case 't': builder.Append('\t'); break;
                        case 'u': builder.Append(ParseUnicodeEscape()); break;
                        default: throw Error($"unsupported escape sequence '\\{escape}'");
                    }

                    continue;
                }

                if (c < 0x20) throw Error("unescaped control character in string");
                builder.Append(c);
            }
        }

        private char ParseUnicodeEscape()
        {
            if (_pos + 4 > _text.Length) throw Error("truncated \\u escape");
            var value = 0;
            for (var i = 0; i < 4; i++)
            {
                var c = _text[_pos + i];
                var digit = c switch
                {
                    >= '0' and <= '9' => c - '0',
                    >= 'a' and <= 'f' => c - 'a' + 10,
                    >= 'A' and <= 'F' => c - 'A' + 10,
                    _ => -1,
                };
                if (digit < 0) throw Error("invalid hex digit in \\u escape");
                value = (value << 4) | digit;
            }

            _pos += 4;
            return (char)value;
        }

        private JsonNumber ParseNumber()
        {
            var start = _pos;
            if (_text[_pos] == '-') _pos++;

            if (AtEnd) throw Error("unexpected end of input in a number");
            if (_text[_pos] == '0')
            {
                _pos++;
                if (!AtEnd && _text[_pos] >= '0' && _text[_pos] <= '9')
                    throw Error("numbers may not have leading zeros");
            }
            else if (_text[_pos] >= '1' && _text[_pos] <= '9')
            {
                while (!AtEnd && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
            }
            else
            {
                throw Error("expected a digit after '-'");
            }

            if (!AtEnd && _text[_pos] == '.')
            {
                _pos++;
                if (AtEnd || _text[_pos] < '0' || _text[_pos] > '9')
                    throw Error("expected a digit after the decimal point");
                while (!AtEnd && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
            }

            if (!AtEnd && (_text[_pos] == 'e' || _text[_pos] == 'E'))
            {
                _pos++;
                if (!AtEnd && (_text[_pos] == '+' || _text[_pos] == '-')) _pos++;
                if (AtEnd || _text[_pos] < '0' || _text[_pos] > '9')
                    throw Error("expected a digit in the exponent");
                while (!AtEnd && _text[_pos] >= '0' && _text[_pos] <= '9') _pos++;
            }

            var text = _text.Substring(start, _pos - start);
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw Error($"invalid number '{text}'");
            if (double.IsNaN(value) || double.IsInfinity(value))
                throw Error($"number '{text}' is out of range");
            return new JsonNumber(value, text);
        }

        private void Expect(string literal)
        {
            if (_pos + literal.Length > _text.Length ||
                string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) != 0)
            {
                throw Error($"expected '{literal}'");
            }

            _pos += literal.Length;
        }
    }
}
