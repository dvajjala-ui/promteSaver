// Tiny, dependency-free JSON reader/writer for the single Phase 6 AI
// request/response. It exists so the one network feature pulls in NO new
// assembly reference (no System.Web.Extensions / System.Runtime.Serialization,
// no NuGet, no Newtonsoft) and stays in the hand-rolled spirit of the rest of
// the engine (Fingerprints, Redaction, the capture parser).
//
// Scope and shape:
//   * Parse(string)  -> an object graph of exactly these node types:
//                       Dictionary<string,object> | List<object> | string |
//                       double | bool | null. Numbers are always double, so
//                       large and scientific forms round-trip through the CLR's
//                       own double parser.
//   * Write(object)  -> serializes that same graph back to a compact JSON text,
//                       escaping " \ \b \f \n \r \t, every control char < 0x20
//                       as \uXXXX, and U+2028 / U+2029 (so the body is safe to
//                       drop inside any transport or script context).
//   * Get / At / Str -> terse, null-tolerant navigation so AiClient can pull
//                       choices[0].message.content and finish_reason without a
//                       cast or a null check at every hop.
//
// Safety: input is treated as untrusted data. Parse rejects input over a fixed
// size cap and nesting deeper than a fixed limit, and throws FormatException on
// anything malformed; callers are expected to catch and map that to a safe,
// generic error (never echoing provider bytes). Pure, stateless, no I/O. C# 5.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TypingRecorder {

    /// <summary>
    /// Minimal recursive-descent JSON parser and compact writer for the one AI
    /// request/response. See the file header for the supported node graph and
    /// the fail-closed guarantees.
    /// </summary>
    internal static class MiniJson {

        // Hard caps so a hostile or runaway response can never exhaust memory or
        // the stack. The AI client itself only reads up to ~96 KB of response, so
        // a 256 KiB character cap is comfortably above any legitimate body.
        const int MaxInputLength = 256 * 1024;
        const int MaxDepth = 64;

        // ---- Public API -------------------------------------------------------

        /// <summary>
        /// Parses <paramref name="json"/> into an object graph of
        /// Dictionary&lt;string,object&gt; | List&lt;object&gt; | string | double
        /// | bool | null. Throws <see cref="FormatException"/> on any malformed,
        /// oversized or over-nested input.
        /// </summary>
        internal static object Parse(string json) {
            if (json == null) throw new FormatException("JSON input was null.");
            if (json.Length > MaxInputLength) throw new FormatException("JSON input exceeds the size limit.");
            Parser p = new Parser(json);
            p.SkipByteOrderMark();
            object value = p.ParseValue(0);
            p.SkipWhitespace();
            if (!p.AtEnd) throw new FormatException("Unexpected trailing content after JSON value.");
            return value;
        }

        /// <summary>Serializes a supported node graph to a compact JSON string.</summary>
        internal static string Write(object value) {
            StringBuilder sb = new StringBuilder();
            WriteValue(sb, value, 0);
            return sb.ToString();
        }

        /// <summary>
        /// Returns the value stored under <paramref name="key"/> when
        /// <paramref name="node"/> is an object, else null. Never throws.
        /// </summary>
        internal static object Get(object node, string key) {
            IDictionary<string, object> dict = node as IDictionary<string, object>;
            if (dict == null || key == null) return null;
            object value;
            if (dict.TryGetValue(key, out value)) return value;
            return null;
        }

        /// <summary>
        /// Returns element <paramref name="index"/> when <paramref name="node"/>
        /// is an array and the index is in range, else null. Never throws.
        /// </summary>
        internal static object At(object node, int index) {
            IList<object> list = node as IList<object>;
            if (list == null || index < 0 || index >= list.Count) return null;
            return list[index];
        }

        /// <summary>Returns <paramref name="node"/> as a string, or null for any other node type.</summary>
        internal static string Str(object node) {
            return node as string;
        }

        // ---- Writer -----------------------------------------------------------

        static void WriteValue(StringBuilder sb, object value, int depth) {
            if (depth > MaxDepth) throw new FormatException("JSON nesting too deep to serialize.");

            if (value == null) { sb.Append("null"); return; }

            string s = value as string;
            if (s != null) { WriteString(sb, s); return; }

            if (value is bool) { sb.Append(((bool)value) ? "true" : "false"); return; }

            // Numbers. The documented graph only produces double, but the AI client
            // builds the request from literals, so accept the common boxed numeric
            // types too and format them all with the invariant culture.
            if (value is double) { WriteDouble(sb, (double)value); return; }
            if (value is float) { WriteDouble(sb, (double)(float)value); return; }
            if (value is int) { sb.Append(((int)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is long) { sb.Append(((long)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is short) { sb.Append(((short)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is byte) { sb.Append(((byte)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is sbyte) { sb.Append(((sbyte)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is uint) { sb.Append(((uint)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is ushort) { sb.Append(((ushort)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is ulong) { sb.Append(((ulong)value).ToString(CultureInfo.InvariantCulture)); return; }
            if (value is decimal) { sb.Append(((decimal)value).ToString(CultureInfo.InvariantCulture)); return; }

            IDictionary<string, object> dict = value as IDictionary<string, object>;
            if (dict != null) { WriteObject(sb, dict, depth); return; }

            // Any sequence (List<object>, List<Dictionary<..>>, object[], ...) is
            // written as an array. Checked AFTER the dictionary branch because a
            // dictionary is also enumerable (of key/value pairs).
            System.Collections.IEnumerable seq = value as System.Collections.IEnumerable;
            if (seq != null) { WriteArray(sb, seq, depth); return; }

            throw new FormatException("Unsupported value type for JSON serialization: " + value.GetType().FullName);
        }

        static void WriteObject(StringBuilder sb, IDictionary<string, object> dict, int depth) {
            sb.Append('{');
            bool first = true;
            foreach (KeyValuePair<string, object> kv in dict) {
                if (!first) sb.Append(',');
                first = false;
                WriteString(sb, kv.Key == null ? "" : kv.Key);
                sb.Append(':');
                WriteValue(sb, kv.Value, depth + 1);
            }
            sb.Append('}');
        }

        static void WriteArray(StringBuilder sb, System.Collections.IEnumerable list, int depth) {
            sb.Append('[');
            bool first = true;
            foreach (object item in list) {
                if (!first) sb.Append(',');
                first = false;
                WriteValue(sb, item, depth + 1);
            }
            sb.Append(']');
        }

        static void WriteDouble(StringBuilder sb, double d) {
            if (double.IsNaN(d) || double.IsInfinity(d))
                throw new FormatException("Cannot serialize NaN or Infinity to JSON.");
            // "R" (round-trip) keeps 0.3 as "0.3" and whole doubles as "1200".
            sb.Append(d.ToString("R", CultureInfo.InvariantCulture));
        }

        static void WriteString(StringBuilder sb, string s) {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++) {
                char c = s[i];
                switch (c) {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        // Control characters and the two line/paragraph separators
                        // are emitted as \uXXXX so the body is safe everywhere.
                        if (c < ' ' || c == '\u2028' || c == '\u2029') {
                            AppendUnicodeEscape(sb, c);
                        } else {
                            sb.Append(c);
                        }
                        break;
                }
            }
            sb.Append('"');
        }

        static void AppendUnicodeEscape(StringBuilder sb, char c) {
            sb.Append("\\u");
            sb.Append(HexDigit((c >> 12) & 0xF));
            sb.Append(HexDigit((c >> 8) & 0xF));
            sb.Append(HexDigit((c >> 4) & 0xF));
            sb.Append(HexDigit(c & 0xF));
        }

        static char HexDigit(int v) {
            if (v < 10) return (char)('0' + v);
            return (char)('a' + (v - 10));
        }

        // ---- Parser -----------------------------------------------------------

        // A tiny cursor over the input. Kept as a private nested type so the whole
        // module still presents a single public static surface.
        sealed class Parser {
            readonly string _s;
            int _i;

            internal Parser(string s) {
                _s = s;
                _i = 0;
            }

            internal bool AtEnd {
                get { return _i >= _s.Length; }
            }

            // Tolerate a single leading UTF-8 BOM, which some decoders leave at the
            // front of the decoded string; everything else stays strict.
            internal void SkipByteOrderMark() {
                if (_i < _s.Length && _s[_i] == '﻿') _i++;
            }

            internal void SkipWhitespace() {
                while (_i < _s.Length) {
                    char c = _s[_i];
                    if (c == ' ' || c == '\t' || c == '\n' || c == '\r') _i++;
                    else break;
                }
            }

            internal object ParseValue(int depth) {
                if (depth > MaxDepth) throw new FormatException("JSON nesting too deep.");
                SkipWhitespace();
                if (AtEnd) throw new FormatException("Unexpected end of JSON input.");
                char c = _s[_i];
                switch (c) {
                    case '{': return ParseObject(depth);
                    case '[': return ParseArray(depth);
                    case '"': return ParseString();
                    case 't': return ParseLiteral("true", true);
                    case 'f': return ParseLiteral("false", false);
                    case 'n': return ParseLiteral("null", null);
                    default:
                        if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
                        throw new FormatException("Unexpected character in JSON.");
                }
            }

            object ParseObject(int depth) {
                _i++; // consume '{'
                Dictionary<string, object> dict = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipWhitespace();
                if (!AtEnd && _s[_i] == '}') { _i++; return dict; }
                while (true) {
                    SkipWhitespace();
                    if (AtEnd || _s[_i] != '"') throw new FormatException("Expected string key in JSON object.");
                    string key = ParseString();
                    SkipWhitespace();
                    if (AtEnd || _s[_i] != ':') throw new FormatException("Expected ':' in JSON object.");
                    _i++; // consume ':'
                    object val = ParseValue(depth + 1);
                    // Last value wins on a duplicate key; the indexer avoids an
                    // ArgumentException and keeps parsing fail-safe.
                    dict[key] = val;
                    SkipWhitespace();
                    if (AtEnd) throw new FormatException("Unterminated JSON object.");
                    char c = _s[_i];
                    if (c == ',') { _i++; continue; }
                    if (c == '}') { _i++; break; }
                    throw new FormatException("Expected ',' or '}' in JSON object.");
                }
                return dict;
            }

            object ParseArray(int depth) {
                _i++; // consume '['
                List<object> list = new List<object>();
                SkipWhitespace();
                if (!AtEnd && _s[_i] == ']') { _i++; return list; }
                while (true) {
                    object val = ParseValue(depth + 1);
                    list.Add(val);
                    SkipWhitespace();
                    if (AtEnd) throw new FormatException("Unterminated JSON array.");
                    char c = _s[_i];
                    if (c == ',') { _i++; continue; }
                    if (c == ']') { _i++; break; }
                    throw new FormatException("Expected ',' or ']' in JSON array.");
                }
                return list;
            }

            string ParseString() {
                _i++; // consume opening '"'
                StringBuilder sb = new StringBuilder();
                while (true) {
                    if (AtEnd) throw new FormatException("Unterminated JSON string.");
                    char c = _s[_i++];
                    if (c == '"') break;
                    if (c == '\\') {
                        if (AtEnd) throw new FormatException("Unterminated escape in JSON string.");
                        char e = _s[_i++];
                        switch (e) {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            // A \uXXXX escape yields one UTF-16 code unit; a surrogate
                            // pair is simply two escapes whose units are appended in
                            // order, which reconstitutes the pair in the CLR string.
                            case 'u': sb.Append(ParseHex4()); break;
                            default: throw new FormatException("Invalid escape in JSON string.");
                        }
                    } else if (c < ' ') {
                        throw new FormatException("Unescaped control character in JSON string.");
                    } else {
                        sb.Append(c);
                    }
                }
                return sb.ToString();
            }

            char ParseHex4() {
                if (_i + 4 > _s.Length) throw new FormatException("Truncated \\u escape in JSON string.");
                int value = 0;
                for (int k = 0; k < 4; k++) {
                    char h = _s[_i++];
                    int d;
                    if (h >= '0' && h <= '9') d = h - '0';
                    else if (h >= 'a' && h <= 'f') d = h - 'a' + 10;
                    else if (h >= 'A' && h <= 'F') d = h - 'A' + 10;
                    else throw new FormatException("Invalid hex digit in \\u escape.");
                    value = (value << 4) | d;
                }
                return (char)value;
            }

            object ParseNumber() {
                int start = _i;
                if (!AtEnd && _s[_i] == '-') _i++;

                // Integer part: a single 0, or a non-zero digit run (no leading zeros).
                if (AtEnd) throw new FormatException("Invalid number in JSON.");
                if (_s[_i] == '0') {
                    _i++;
                } else if (_s[_i] >= '1' && _s[_i] <= '9') {
                    _i++;
                    while (!AtEnd && _s[_i] >= '0' && _s[_i] <= '9') _i++;
                } else {
                    throw new FormatException("Invalid number in JSON.");
                }

                // Optional fraction.
                if (!AtEnd && _s[_i] == '.') {
                    _i++;
                    if (AtEnd || _s[_i] < '0' || _s[_i] > '9') throw new FormatException("Invalid number fraction in JSON.");
                    while (!AtEnd && _s[_i] >= '0' && _s[_i] <= '9') _i++;
                }

                // Optional exponent.
                if (!AtEnd && (_s[_i] == 'e' || _s[_i] == 'E')) {
                    _i++;
                    if (!AtEnd && (_s[_i] == '+' || _s[_i] == '-')) _i++;
                    if (AtEnd || _s[_i] < '0' || _s[_i] > '9') throw new FormatException("Invalid number exponent in JSON.");
                    while (!AtEnd && _s[_i] >= '0' && _s[_i] <= '9') _i++;
                }

                string num = _s.Substring(start, _i - start);
                double result;
                if (!double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out result))
                    throw new FormatException("Unparseable number in JSON.");
                return result;
            }

            object ParseLiteral(string literal, object value) {
                if (_i + literal.Length > _s.Length) throw new FormatException("Invalid JSON literal.");
                for (int k = 0; k < literal.Length; k++) {
                    if (_s[_i + k] != literal[k]) throw new FormatException("Invalid JSON literal.");
                }
                _i += literal.Length;
                return value;
            }
        }
    }
}
