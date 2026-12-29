using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Text.RegularExpressions;

namespace Workbench.UsedBlocks
{
    internal sealed class JsonNonIntegerValue
    {
        internal static readonly JsonNonIntegerValue Instance = new JsonNonIntegerValue();
        private JsonNonIntegerValue() { }
    }

    internal sealed class JsonObject
    {
        private readonly Dictionary<string, int> _map = new Dictionary<string, int>(StringComparer.Ordinal);
        public readonly List<string> Keys = new List<string>();
        public readonly List<object> Values = new List<object>();

        public int Count { get { return Keys.Count; } }

        public bool Add(string key, object value)
        {
            if (_map.ContainsKey(key)) { return false; }
            _map[key] = Keys.Count;
            Keys.Add(key);
            Values.Add(value);
            return true;
        }

        public bool ContainsKey(string key)
        {
            return _map.ContainsKey(key);
        }

        public bool TryGetValue(string key, out object value)
        {
            int idx;
            if (_map.TryGetValue(key, out idx))
            {
                value = Values[idx];
                return true;
            }
            value = null;
            return false;
        }

        public object this[string key]
        {
            get
            {
                int idx;
                if (!_map.TryGetValue(key, out idx)) { throw new KeyNotFoundException(key); }
                return Values[idx];
            }
        }
    }

    internal sealed class StrictJsonParser
    {
        private readonly string _text;
        private int _pos;
        private static readonly Regex NumberRegex = new Regex("\\G-?(?:0|[1-9][0-9]*)(?:\\.[0-9]+)?(?:[eE][+-]?[0-9]+)?", RegexOptions.CultureInvariant);

        private readonly CancellationToken _ct;

        private StrictJsonParser(string text, CancellationToken ct)
        {
            _ct = ct;
            _text = text ?? string.Empty;
        }

        public static object Parse(string text, CancellationToken ct = default(CancellationToken))
        {
            StrictJsonParser parser = new StrictJsonParser(text, ct);
            parser.SkipWhitespace();
            object value = parser.ParseValue(0);
            parser.SkipWhitespace();
            if (parser._pos != parser._text.Length)
            {
                throw parser.SyntaxError("JSON 末尾存在多余字符。");
            }
            return value;
        }

        public static object ParseUtf8(byte[] raw, CancellationToken ct = default(CancellationToken))
        {
            byte[] bytes = raw ?? new byte[0];
            int offset = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) { offset = 3; }
            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes, offset, bytes.Length - offset);
            }
            catch (Exception ex)
            {
                throw new UsedBlockValidationException("JSON 无法读取，请保存为 UTF-8 并检查语法：" + ex.Message, ex);
            }
            return Parse(text, ct);
        }

        private UsedBlockValidationException SyntaxError(string detail)
        {
            return new UsedBlockValidationException("JSON 无法读取，请保存为 UTF-8 并检查语法：" + detail);
        }

        private void SkipWhitespace()
        {
            while (_pos < _text.Length)
            {
                char c = _text[_pos];
                if (c == ' ' || c == '\t' || c == '\n' || c == '\r') { _pos++; }
                else { break; }
            }
        }

        private bool ConsumeLiteral(string literal)
        {
            if (_pos + literal.Length <= _text.Length && string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) == 0)
            {
                _pos += literal.Length;
                return true;
            }
            return false;
        }

        private object ParseValue(int depth)
        {
            _ct.ThrowIfCancellationRequested();
            if (depth > 512) { throw SyntaxError("JSON 嵌套层级过深。"); }
            if (_pos >= _text.Length) { throw SyntaxError("JSON 意外结束，缺少值。"); }
            char c = _text[_pos];
            switch (c)
            {
                case '{': return ParseObject(depth + 1);
                case '[': return ParseArray(depth + 1);
                case '"': return ParseString();
                case 't':
                    if (ConsumeLiteral("true")) { return true; }
                    break;
                case 'f':
                    if (ConsumeLiteral("false")) { return false; }
                    break;
                case 'n':
                    if (ConsumeLiteral("null")) { return null; }
                    break;
                case 'N':
                    if (ConsumeLiteral("NaN")) { throw new UsedBlockValidationException("JSON 不允许 NaN。"); }
                    break;
                case 'I':
                    if (ConsumeLiteral("Infinity")) { throw new UsedBlockValidationException("JSON 不允许 Infinity。"); }
                    break;
                default:
                    if (c == '-' || (c >= '0' && c <= '9')) { return ParseNumber(); }
                    break;
            }
            throw SyntaxError(string.Format(CultureInfo.InvariantCulture, "位置 {0} 附近存在无法识别的 JSON 标记。", _pos));
        }

        private object ParseNumber()
        {
            if (_text[_pos] == '-' && _pos + 1 < _text.Length && _text[_pos + 1] == 'I')
            {
                if (ConsumeLiteral("-Infinity")) { throw new UsedBlockValidationException("JSON 不允许 -Infinity。"); }
            }
            Match m = NumberRegex.Match(_text, _pos);
            if (!m.Success) { throw SyntaxError("数字格式无效。"); }
            string token = m.Value;
            _pos = m.Index + m.Length;
            if (token.IndexOf('.') >= 0 || token.IndexOf('e') >= 0 || token.IndexOf('E') >= 0)
            {
                return JsonNonIntegerValue.Instance;
            }
            BigInteger value;
            if (!BigInteger.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value))
            {
                return JsonNonIntegerValue.Instance;
            }
            return value;
        }

        private JsonObject ParseObject(int depth)
        {
            _pos++;
            JsonObject obj = new JsonObject();
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == '}') { _pos++; return obj; }
            while (true)
            {
                SkipWhitespace();
                if (_pos >= _text.Length || _text[_pos] != '"') { throw SyntaxError("JSON 对象的键必须是双引号字符串。"); }
                string key = ParseString();
                SkipWhitespace();
                if (_pos >= _text.Length || _text[_pos] != ':') { throw SyntaxError("JSON 对象键后缺少冒号。"); }
                _pos++;
                SkipWhitespace();
                object val = ParseValue(depth);
                if (!obj.Add(key, val))
                {
                    throw new UsedBlockValidationException(string.Format(CultureInfo.InvariantCulture, "JSON 中存在重复字段或 case 名称 '{0}'，请先修正脚本。", key));
                }
                SkipWhitespace();
                if (_pos >= _text.Length) { throw SyntaxError("JSON 对象未闭合。"); }
                char sep = _text[_pos++];
                if (sep == '}') { return obj; }
                if (sep != ',') { throw SyntaxError("JSON 对象成员之间缺少逗号。"); }
            }
        }

        private List<object> ParseArray(int depth)
        {
            _pos++;
            List<object> list = new List<object>();
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == ']') { _pos++; return list; }
            while (true)
            {
                SkipWhitespace();
                list.Add(ParseValue(depth));
                SkipWhitespace();
                if (_pos >= _text.Length) { throw SyntaxError("JSON 数组未闭合。"); }
                char sep = _text[_pos++];
                if (sep == ']') { return list; }
                if (sep != ',') { throw SyntaxError("JSON 数组元素之间缺少逗号。"); }
            }
        }

        private string ParseString()
        {
            _pos++;
            StringBuilder sb = new StringBuilder();
            while (_pos < _text.Length)
            {
                char c = _text[_pos++];
                if (c == '"') { return sb.ToString(); }
                if (c < 0x20) { throw SyntaxError("字符串中包含未转义的控制字符。"); }
                if (c != '\\')
                {
                    sb.Append(c);
                    continue;
                }
                if (_pos >= _text.Length) { throw SyntaxError("字符串转义不完整。"); }
                char esc = _text[_pos++];
                switch (esc)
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
                        if (_pos + 4 > _text.Length) { throw SyntaxError("\\u 转义不完整。"); }
                        int code = 0;
                        for (int i = 0; i < 4; i++)
                        {
                            char h = _text[_pos++];
                            int d;
                            if (h >= '0' && h <= '9') { d = h - '0'; }
                            else if (h >= 'a' && h <= 'f') { d = h - 'a' + 10; }
                            else if (h >= 'A' && h <= 'F') { d = h - 'A' + 10; }
                            else { throw SyntaxError("\\u 转义包含非十六进制字符。"); }
                            code = (code << 4) | d;
                        }
                        sb.Append((char)code);
                        break;
                    default:
                        throw SyntaxError("字符串包含不支持的转义序列。");
                }
            }
            throw SyntaxError("字符串未以双引号闭合。");
        }
    }
}
