using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Workbench.Core.Links
{
    internal enum StrictJsonKind
    {
        Object,
        Array,
        String,
        Number,
        Boolean,
        Null
    }

    internal sealed class StrictJsonMember
    {
        public string Name { get; set; } = string.Empty;
        public string RawKey { get; set; } = string.Empty;
        public StrictJsonValue Value { get; set; } = new StrictJsonValue();
        public int KeyStart { get; set; }
    }

    internal sealed class StrictJsonValue
    {
        public StrictJsonKind Kind { get; set; }
        public int Start { get; set; }
        public int End { get; set; }
        public string? StringValue { get; set; }
        public List<StrictJsonMember>? Members { get; set; }
        public List<StrictJsonValue>? Items { get; set; }

        public string GetRaw(string text)
        {
            return text.Substring(Start, End - Start);
        }
    }

    internal sealed class StrictJsonException : Exception
    {
        public int Position { get; }
        public string Path { get; }

        public StrictJsonException(string message, int position, string? path = null)
            : base(message)
        {
            Position = position;
            Path = path ?? string.Empty;
        }
    }

    internal static class StrictJsonScanner
    {
        private const int MaxDepth = 128;

        private sealed class Scanner
        {
            private readonly string _text;
            private int _pos;
            private string _currentPath = string.Empty;

            public Scanner(string text)
            {
                _text = text;
                _pos = 0;
            }

            public StrictJsonValue ParseRoot()
            {
                _currentPath = string.Empty;
                SkipWhitespace();
                if (_pos >= _text.Length)
                {
                    throw Error("JSON 文本为空或仅包含空白", _pos);
                }

                StrictJsonValue root = ParseValue(0, string.Empty);
                _currentPath = string.Empty;
                SkipWhitespace();
                if (_pos < _text.Length)
                {
                    throw Error("根节点之后存在尾随内容：" + DescribeTokenAt(_pos), _pos);
                }

                return root;
            }

            private StrictJsonValue ParseValue(int depth, string path)
            {
                _currentPath = path;
                SkipWhitespace();
                if (depth > MaxDepth)
                {
                    throw Error("JSON 嵌套层级超过上限 " + MaxDepth.ToString(CultureInfo.InvariantCulture), _pos);
                }
                if (_pos >= _text.Length)
                {
                    throw Error("意外到达文本末尾，缺少 JSON 值", _pos);
                }

                char c = _text[_pos];
                switch (c)
                {
                    case '{': return ParseObject(depth, path);
                    case '[': return ParseArray(depth, path);
                    case '"': return ParseStringValue(path);
                    case 't': return ParseLiteral("true", StrictJsonKind.Boolean);
                    case 'f': return ParseLiteral("false", StrictJsonKind.Boolean);
                    case 'n': return ParseLiteral("null", StrictJsonKind.Null);
                    default:
                        if (c == '-' || (c >= '0' && c <= '9'))
                        {
                            return ParseNumberValue();
                        }
                        throw Error("无法识别的 JSON 值标记 " + DescribeTokenAt(_pos) + "（禁止 NaN/Infinity/单引号/注释等）", _pos);
                }
            }

            private StrictJsonValue ParseObject(int depth, string path)
            {
                _currentPath = path;
                int start = _pos;
                _pos++;
                var members = new List<StrictJsonMember>();
                var seen = new HashSet<string>(StringComparer.Ordinal);

                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == '}')
                {
                    _pos++;
                    return new StrictJsonValue { Kind = StrictJsonKind.Object, Start = start, End = _pos, Members = members };
                }

                while (true)
                {
                    _currentPath = path;
                    SkipWhitespace();
                    if (_pos >= _text.Length)
                    {
                        throw Error("对象未闭合，缺少 '}'", _pos);
                    }
                    if (_text[_pos] != '"')
                    {
                        throw Error("对象属性键必须为双引号字符串（禁止单引号或无引号键）", _pos);
                    }

                    int keyStart = _pos;
                    string key = ParseStringRaw();
                    int keyEnd = _pos;
                    string memberPath = CombinePropertyPath(path, key);
                    _currentPath = memberPath;
                    if (!seen.Add(key))
                    {
                        throw Error("对象中存在同名重复键 \"" + key + "\"", keyStart);
                    }

                    SkipWhitespace();
                    if (_pos >= _text.Length || _text[_pos] != ':')
                    {
                        throw Error("对象属性 \"" + key + "\" 后缺少 ':'", _pos);
                    }
                    _pos++;

                    StrictJsonValue val = ParseValue(depth + 1, memberPath);
                    members.Add(new StrictJsonMember
                    {
                        Name = key,
                        RawKey = _text.Substring(keyStart, keyEnd - keyStart),
                        Value = val,
                        KeyStart = keyStart
                    });

                    _currentPath = path;
                    SkipWhitespace();
                    if (_pos >= _text.Length)
                    {
                        throw Error("对象未闭合，缺少 '}'", _pos);
                    }
                    if (_text[_pos] == '}')
                    {
                        _pos++;
                        break;
                    }
                    if (_text[_pos] != ',')
                    {
                        throw Error("对象属性值后必须为 ',' 或 '}'（禁止注释或多余标记）", _pos);
                    }

                    _pos++;
                    SkipWhitespace();
                    if (_pos < _text.Length && _text[_pos] == '}')
                    {
                        throw Error("对象中不允许尾随逗号", _pos);
                    }
                }

                _currentPath = path;
                return new StrictJsonValue { Kind = StrictJsonKind.Object, Start = start, End = _pos, Members = members };
            }

            private StrictJsonValue ParseArray(int depth, string path)
            {
                _currentPath = path;
                int start = _pos;
                _pos++;
                var items = new List<StrictJsonValue>();

                SkipWhitespace();
                if (_pos < _text.Length && _text[_pos] == ']')
                {
                    _pos++;
                    return new StrictJsonValue { Kind = StrictJsonKind.Array, Start = start, End = _pos, Items = items };
                }

                while (true)
                {
                    string itemPath = path + "[" + items.Count.ToString(CultureInfo.InvariantCulture) + "]";
                    _currentPath = itemPath;
                    StrictJsonValue val = ParseValue(depth + 1, itemPath);
                    items.Add(val);

                    _currentPath = path;
                    SkipWhitespace();
                    if (_pos >= _text.Length)
                    {
                        throw Error("数组未闭合，缺少 ']'", _pos);
                    }
                    if (_text[_pos] == ']')
                    {
                        _pos++;
                        break;
                    }
                    if (_text[_pos] != ',')
                    {
                        throw Error("数组元素后必须为 ',' 或 ']'", _pos);
                    }

                    _pos++;
                    SkipWhitespace();
                    if (_pos < _text.Length && _text[_pos] == ']')
                    {
                        throw Error("数组中不允许尾随逗号", _pos);
                    }
                }

                _currentPath = path;
                return new StrictJsonValue { Kind = StrictJsonKind.Array, Start = start, End = _pos, Items = items };
            }

            private StrictJsonValue ParseStringValue(string path)
            {
                _currentPath = path;
                int start = _pos;
                string value = ParseStringRaw();
                return new StrictJsonValue
                {
                    Kind = StrictJsonKind.String,
                    Start = start,
                    End = _pos,
                    StringValue = value
                };
            }

            private string ParseStringRaw()
            {
                int openPos = _pos;
                _pos++;
                var sb = new StringBuilder();

                while (_pos < _text.Length)
                {
                    char ch = _text[_pos];
                    if (ch == '"')
                    {
                        _pos++;
                        return sb.ToString();
                    }

                    if (ch < 0x20)
                    {
                        throw Error("字符串包含未转义的控制字符 (<0x20)", _pos);
                    }

                    if (ch == '\\')
                    {
                        int escStart = _pos;
                        _pos++;
                        if (_pos >= _text.Length)
                        {
                            throw Error("字符串转义序列不完整", openPos);
                        }

                        char esc = _text[_pos];
                        _pos++;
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
                                int code = ReadFourHexDigits(escStart);
                                if (code >= 0xD800 && code <= 0xDBFF)
                                {
                                    if (_pos + 6 > _text.Length || _text[_pos] != '\\' || _text[_pos + 1] != 'u')
                                    {
                                        throw Error("高代理项 \\u 转义后必须紧跟低代理项 \\uXXXX（禁止孤立高代理项）", escStart);
                                    }
                                    int lowEscStart = _pos;
                                    _pos += 2;
                                    int lowCode = ReadFourHexDigits(lowEscStart);
                                    if (lowCode < 0xDC00 || lowCode > 0xDFFF)
                                    {
                                        throw Error("高代理项 \\u 转义后未紧跟有效的低代理项（0xDC00..0xDFFF）", lowEscStart);
                                    }
                                    sb.Append((char)code);
                                    sb.Append((char)lowCode);
                                }
                                else if (code >= 0xDC00 && code <= 0xDFFF)
                                {
                                    throw Error("字符串包含孤立的低代理项 \\u 转义（0xDC00..0xDFFF）", escStart);
                                }
                                else
                                {
                                    sb.Append((char)code);
                                }
                                break;
                            default:
                                throw Error("非法的字符串转义序列 '\\" + esc + "'", escStart);
                        }
                        continue;
                    }

                    if (char.IsSurrogate(ch))
                    {
                        if (char.IsHighSurrogate(ch) && _pos + 1 < _text.Length && char.IsLowSurrogate(_text[_pos + 1]))
                        {
                            sb.Append(ch);
                            sb.Append(_text[_pos + 1]);
                            _pos += 2;
                            continue;
                        }
                        throw Error("字符串包含未配对的 UTF-16 代理项", _pos);
                    }

                    sb.Append(ch);
                    _pos++;
                }

                throw Error("字符串未闭合，缺少结束双引号", openPos);
            }

            private int ReadFourHexDigits(int errorPosition)
            {
                if (_pos + 4 > _text.Length)
                {
                    throw Error("\\u 转义后不足 4 位十六进制数字", errorPosition);
                }
                int code = 0;
                for (int k = 0; k < 4; k++)
                {
                    int hex = HexValue(_text[_pos + k]);
                    if (hex < 0)
                    {
                        throw Error("\\u 转义包含非法十六进制字符", errorPosition);
                    }
                    code = (code << 4) | hex;
                }
                _pos += 4;
                return code;
            }

            private StrictJsonValue ParseNumberValue()
            {
                int start = _pos;
                if (_text[_pos] == '-')
                {
                    _pos++;
                    if (_pos >= _text.Length || !IsDigit(_text[_pos]))
                    {
                        throw Error("'-' 后必须紧跟数字", start);
                    }
                }

                if (_text[_pos] == '0')
                {
                    _pos++;
                    if (_pos < _text.Length && IsDigit(_text[_pos]))
                    {
                        throw Error("JSON 数字不允许前导零", start);
                    }
                }
                else
                {
                    while (_pos < _text.Length && IsDigit(_text[_pos]))
                    {
                        _pos++;
                    }
                }

                if (_pos < _text.Length && _text[_pos] == '.')
                {
                    _pos++;
                    if (_pos >= _text.Length || !IsDigit(_text[_pos]))
                    {
                        throw Error("小数点后必须至少有一位数字", start);
                    }
                    while (_pos < _text.Length && IsDigit(_text[_pos]))
                    {
                        _pos++;
                    }
                }

                if (_pos < _text.Length && (_text[_pos] == 'e' || _text[_pos] == 'E'))
                {
                    _pos++;
                    if (_pos < _text.Length && (_text[_pos] == '+' || _text[_pos] == '-'))
                    {
                        _pos++;
                    }
                    if (_pos >= _text.Length || !IsDigit(_text[_pos]))
                    {
                        throw Error("指数部分必须包含数字", start);
                    }
                    while (_pos < _text.Length && IsDigit(_text[_pos]))
                    {
                        _pos++;
                    }
                }

                EnsureTokenBoundary("数字");
                return new StrictJsonValue { Kind = StrictJsonKind.Number, Start = start, End = _pos };
            }

            private StrictJsonValue ParseLiteral(string literal, StrictJsonKind kind)
            {
                int start = _pos;
                if (_pos + literal.Length > _text.Length ||
                    string.CompareOrdinal(_text, _pos, literal, 0, literal.Length) != 0)
                {
                    throw Error("非法 JSON 字面量 " + DescribeTokenAt(_pos), start);
                }

                _pos += literal.Length;
                EnsureTokenBoundary("字面量");
                return new StrictJsonValue { Kind = kind, Start = start, End = _pos, StringValue = literal };
            }

            private void EnsureTokenBoundary(string tokenKind)
            {
                if (_pos >= _text.Length)
                {
                    return;
                }
                char c = _text[_pos];
                if (IsWhitespaceChar(c) || c == ',' || c == ']' || c == '}')
                {
                    return;
                }
                throw Error(tokenKind + "后紧跟非法字符：" + DescribeTokenAt(_pos), _pos);
            }

            private void SkipWhitespace()
            {
                while (_pos < _text.Length && IsWhitespaceChar(_text[_pos]))
                {
                    _pos++;
                }
            }

            private string DescribeTokenAt(int pos)
            {
                int end = pos;
                while (end < _text.Length && end - pos < 24)
                {
                    char c = _text[end];
                    if (IsWhitespaceChar(c) || c == ',' || c == ']' || c == '}' || c == '{' || c == '[' || c == ':')
                    {
                        break;
                    }
                    end++;
                }
                if (end == pos)
                {
                    if (pos < _text.Length)
                    {
                        return "'" + _text[pos] + "'";
                    }
                    return "EOF";
                }
                return "\"" + _text.Substring(pos, end - pos) + "\"";
            }

            private StrictJsonException Error(string message, int position)
            {
                string pathText = string.IsNullOrEmpty(_currentPath) ? "$" : _currentPath;
                return new StrictJsonException(
                    message + "（路径 " + pathText + "，" + FormatPosition(_text, position) + "）",
                    position,
                    pathText);
            }
        }

        public static StrictJsonValue Parse(string text)
        {
            if (text == null)
            {
                throw new ArgumentNullException(nameof(text));
            }
            return new Scanner(text).ParseRoot();
        }

        // 词法级预扫描顶层 "version"（忽略大小写变体如 "Version" 及 \uXXXX 转义键）：
        // 忽略子树内重复键或后续字段错误，优先识别 version > 1（含正整数溢出）的未来版本。
        public static string? FindFutureTopLevelVersionToken(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return null;
            }

            int pos = 0;
            SkipWhitespaceRaw(text, ref pos);
            if (pos >= text.Length || text[pos] != '{')
            {
                return null;
            }
            pos++;

            while (true)
            {
                SkipWhitespaceRaw(text, ref pos);
                if (pos >= text.Length || text[pos] != '"')
                {
                    return null;
                }

                string key;
                try
                {
                    key = ReadKeyLenient(text, ref pos);
                }
                catch
                {
                    return null;
                }

                SkipWhitespaceRaw(text, ref pos);
                if (pos >= text.Length || text[pos] != ':')
                {
                    return null;
                }
                pos++;
                SkipWhitespaceRaw(text, ref pos);
                if (pos >= text.Length)
                {
                    return null;
                }

                int valueStart = pos;
                if (!SkipLexicalValue(text, ref pos))
                {
                    return null;
                }
                int valueEnd = pos;

                if (string.Equals(key, "version", StringComparison.OrdinalIgnoreCase))
                {
                    string rawToken = text.Substring(valueStart, valueEnd - valueStart);
                    if (IsFutureVersionIntegerToken(rawToken))
                    {
                        return rawToken;
                    }
                }

                SkipWhitespaceRaw(text, ref pos);
                if (pos >= text.Length || text[pos] != ',')
                {
                    return null;
                }
                pos++;
            }
        }

        private static bool IsFutureVersionIntegerToken(string raw)
        {
            if (string.IsNullOrEmpty(raw) || raw[0] < '1' || raw[0] > '9')
            {
                return false;
            }
            for (int i = 1; i < raw.Length; i++)
            {
                if (!IsDigit(raw[i]))
                {
                    return false;
                }
            }
            return raw.Length > 1 || raw[0] > '1';
        }

        private static void SkipWhitespaceRaw(string text, ref int pos)
        {
            while (pos < text.Length && IsWhitespaceChar(text[pos]))
            {
                pos++;
            }
        }

        private static string ReadKeyLenient(string text, ref int pos)
        {
            pos++;
            var sb = new StringBuilder();
            while (pos < text.Length)
            {
                char ch = text[pos++];
                if (ch == '"')
                {
                    return sb.ToString();
                }
                if (ch == '\\')
                {
                    if (pos >= text.Length)
                    {
                        throw new InvalidDataException("Unterminated escape");
                    }
                    char esc = text[pos++];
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
                            if (pos + 4 > text.Length)
                            {
                                throw new InvalidDataException("Incomplete unicode escape");
                            }
                            int code = 0;
                            for (int k = 0; k < 4; k++)
                            {
                                int hex = HexValue(text[pos + k]);
                                if (hex < 0)
                                {
                                    throw new InvalidDataException("Invalid hex escape");
                                }
                                code = (code << 4) | hex;
                            }
                            pos += 4;
                            sb.Append((char)code);
                            break;
                        default:
                            sb.Append(esc);
                            break;
                    }
                    continue;
                }
                sb.Append(ch);
            }
            throw new InvalidDataException("Unterminated key string");
        }

        private static bool SkipLexicalValue(string text, ref int pos)
        {
            if (pos >= text.Length)
            {
                return false;
            }

            char c = text[pos];
            if (c == '"')
            {
                return SkipStringToken(text, ref pos);
            }

            if (c == '{' || c == '[')
            {
                int depth = 0;
                while (pos < text.Length)
                {
                    char ch = text[pos];
                    if (ch == '"')
                    {
                        if (!SkipStringToken(text, ref pos))
                        {
                            return false;
                        }
                        continue;
                    }
                    if (ch == '{' || ch == '[')
                    {
                        depth++;
                        pos++;
                        continue;
                    }
                    if (ch == '}' || ch == ']')
                    {
                        depth--;
                        pos++;
                        if (depth == 0)
                        {
                            return true;
                        }
                        if (depth < 0)
                        {
                            return false;
                        }
                        continue;
                    }
                    pos++;
                }
                return false;
            }

            int start = pos;
            while (pos < text.Length)
            {
                char ch = text[pos];
                if (IsWhitespaceChar(ch) || ch == ',' || ch == '}' || ch == ']')
                {
                    break;
                }
                pos++;
            }
            return pos > start;
        }

        private static bool SkipStringToken(string text, ref int pos)
        {
            pos++;
            while (pos < text.Length)
            {
                char ch = text[pos];
                if (ch == '\\')
                {
                    pos += 2;
                    if (pos > text.Length)
                    {
                        return false;
                    }
                    continue;
                }
                pos++;
                if (ch == '"')
                {
                    return true;
                }
            }
            return false;
        }

        public static bool TryGetProperty(StrictJsonValue? obj, string name, out StrictJsonValue? value)
        {
            value = null;
            if (obj == null || obj.Members == null)
            {
                return false;
            }
            for (int i = 0; i < obj.Members.Count; i++)
            {
                if (string.Equals(obj.Members[i].Name, name, StringComparison.Ordinal))
                {
                    value = obj.Members[i].Value;
                    return true;
                }
            }
            return false;
        }

        public static string FormatPosition(string? text, int index)
        {
            if (text == null)
            {
                return "偏移 0";
            }
            if (index < 0) { index = 0; }
            if (index > text.Length) { index = text.Length; }

            int line = 1;
            int col = 1;
            for (int i = 0; i < index; i++)
            {
                if (text[i] == '\n')
                {
                    line++;
                    col = 1;
                }
                else
                {
                    col++;
                }
            }
            return string.Format(CultureInfo.InvariantCulture, "第 {0} 行第 {1} 列，偏移 {2}", line, col, index);
        }

        private static string CombinePropertyPath(string parentPath, string key)
        {
            string segment;
            if (IsSimplePathKey(key))
            {
                segment = key;
            }
            else
            {
                string escaped = (key ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
                segment = "[\"" + escaped + "\"]";
            }
            if (string.IsNullOrEmpty(parentPath))
            {
                return segment;
            }
            if (segment.StartsWith("[", StringComparison.Ordinal))
            {
                return parentPath + segment;
            }
            return parentPath + "." + segment;
        }

        private static bool IsSimplePathKey(string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                return false;
            }
            foreach (char c in key)
            {
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '-')
                {
                    return false;
                }
            }
            return true;
        }

        private static bool IsWhitespaceChar(char c)
        {
            return c == ' ' || c == '\t' || c == '\n' || c == '\r';
        }

        private static bool IsDigit(char c)
        {
            return c >= '0' && c <= '9';
        }

        private static int HexValue(char c)
        {
            if (c >= '0' && c <= '9') { return c - '0'; }
            if (c >= 'a' && c <= 'f') { return c - 'a' + 10; }
            if (c >= 'A' && c <= 'F') { return c - 'A' + 10; }
            return -1;
        }
    }
}
