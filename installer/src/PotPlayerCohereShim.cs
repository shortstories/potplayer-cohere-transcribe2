using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

static class PotPlayerCohereShim
{
    // Unique marker embedded in #US heap so SetupHelper can distinguish our shim from PotPlayer's genuine binary
    public const string ShimMarker = "POTPLAYER_COHERE_TRANSCRIBE2_SHIM_V1";

    static readonly string ExeDir = AppDomain.CurrentDomain.BaseDirectory;
    static readonly string ProgramDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "PotPlayerCohereTranscribe2");
    static readonly string LocalAppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PotPlayerCohereTranscribe2");

    static string LogPath = Path.Combine(ProgramDataDir, @"logs\shim.log");

    static readonly HashSet<string> ValuedFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "--model", "-m", "--model_dir", "--device", "-d", "--compute_type",
        "--output_format", "-f", "--output_dir", "-o", "--language", "-l", "--task",
        "--temperature", "--best_of", "--beam_size", "--patience", "--length_penalty",
        "--repetition_penalty", "--no_repeat_ngram_size", "--suppress_blank", "--suppress_tokens",
        "--initial_prompt", "--prefix", "--prompt_reset_on_temperature", "--max_initial_timestamp",
        "--temperature_increment_on_fallback", "--compression_ratio_threshold", "--logprob_threshold",
        "--no_speech_threshold", "--hallucination_silence_threshold", "--clip_timestamps",
        "--max_new_tokens", "--chunk_length", "--hotwords", "--batch_size", "--vad_filter",
        "--vad_threshold", "--vad_min_speech_duration_ms", "--vad_max_speech_duration_s",
        "--vad_min_silence_duration_ms", "--vad_speech_pad_ms", "--vad_window_size_samples",
        "--vad_method", "--vad_device", "--mdx_chunk", "--voc_device", "--diarize", "--diarize_device",
        "--diarize_threads", "--speaker", "--max_comma", "--max_gap", "--max_line_width",
        "--max_line_count", "--reprompt", "--threads", "--min_dist_to_end", "--japanese", "--one_word"
    };

    static readonly Dictionary<string, string> LangMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        { "auto", "auto" }, { "자동", "auto" }, { "detect", "auto" },
        { "ko", "ko" }, { "kor", "ko" }, { "korean", "ko" }, { "한국어", "ko" },
        { "en", "en" }, { "eng", "en" }, { "english", "en" }, { "영어", "en" },
        { "ja", "ja" }, { "jpn", "ja" }, { "japanese", "ja" }, { "일본어", "ja" }, { "日本語", "ja" },
        { "zh", "zh" }, { "zho", "zh" }, { "chi", "zh" }, { "chinese", "zh" }, { "mandarin", "zh" }, { "중국어", "zh" }, { "中文", "zh" },
        { "fr", "fr" }, { "fra", "fr" }, { "fre", "fr" }, { "french", "fr" }, { "프랑스어", "fr" },
        { "de", "de" }, { "deu", "de" }, { "ger", "de" }, { "german", "de" }, { "독일어", "de" },
        { "es", "es" }, { "spa", "es" }, { "spanish", "es" }, { "스페인어", "es" },
        { "ar", "ar" }, { "ara", "ar" }, { "arabic", "ar" }, { "아랍어", "ar" },
        { "it", "it" }, { "ita", "it" }, { "italian", "it" }, { "이탈리아어", "it" },
        { "pt", "pt" }, { "por", "pt" }, { "portuguese", "pt" }, { "포르투갈어", "pt" },
        { "pl", "pl" }, { "pol", "pl" }, { "polish", "pl" }, { "폴란드어", "pl" },
        { "nl", "nl" }, { "nld", "nl" }, { "dut", "nl" }, { "dutch", "nl" }, { "네덜란드어", "nl" },
        { "vi", "vi" }, { "vie", "vi" }, { "vietnamese", "vi" }, { "베트남어", "vi" },
        { "el", "el" }, { "ell", "el" }, { "gre", "el" }, { "greek", "el" }, { "그리스어", "el" }
    };

    static Dictionary<string, string> LoadConfig()
    {
        var cfg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var candList = new List<string>();
        string envCfg = Environment.GetEnvironmentVariable("COHERE_SHIM_CONFIG");
        if (!string.IsNullOrWhiteSpace(envCfg)) candList.Add(envCfg.Trim());
        candList.Add(Path.Combine(LocalAppDataDir, "cohere-shim.ini"));
        candList.Add(Path.Combine(ProgramDataDir, "cohere-shim.ini"));
        candList.Add(Path.Combine(ExeDir, "cohere-shim.ini"));

        foreach (string path in candList)
        {
            if (!File.Exists(path)) continue;
            try
            {
                foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1).Trim();
                    if (!cfg.ContainsKey(k)) cfg[k] = v;
                }
            }
            catch { }
        }
        return cfg;
    }

    static string GetCfg(Dictionary<string, string> cfg, string key, string def)
    {
        string val;
        return cfg.TryGetValue(key, out val) && !string.IsNullOrEmpty(val) ? val : def;
    }

    static int GetCfgInt(Dictionary<string, string> cfg, string key, int def, int minVal, int maxVal)
    {
        string val = GetCfg(cfg, key, "");
        int parsed;
        if (!string.IsNullOrEmpty(val) && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
        {
            if (parsed < minVal) return minVal;
            if (parsed > maxVal) return maxVal;
            return parsed;
        }
        return def;
    }

    static bool GetCfgBool(Dictionary<string, string> cfg, string key, bool def)
    {
        string val = GetCfg(cfg, key, "");
        if (string.IsNullOrEmpty(val)) return def;
        return val.Equals("true", StringComparison.OrdinalIgnoreCase)
            || val.Equals("1", StringComparison.OrdinalIgnoreCase)
            || val.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    static void Log(string msg)
    {
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + msg + Environment.NewLine;
        try
        {
            string dir = Path.GetDirectoryName(LogPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(LogPath, line, new UTF8Encoding(true));
        }
        catch
        {
            try
            {
                string fallbackLog = Path.Combine(Path.GetTempPath(), "potplayer-cohere-shim.log");
                File.AppendAllText(fallbackLog, line, new UTF8Encoding(true));
            }
            catch { }
        }
    }

    static string QuoteArg(string s)
    {
        if (string.IsNullOrEmpty(s)) return "\"\"";
        bool needQuotes = false;
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c) || c == '"') { needQuotes = true; break; }
        }
        if (!needQuotes) return s;

        var sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\')
            {
                backslashes++;
            }
            else if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; }
                sb.Append(c);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    static string NormalizeLanguage(string raw, string fallbackLang)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallbackLang;
        string trimmed = raw.Trim();
        string mapped;
        if (LangMap.TryGetValue(trimmed, out mapped)) return mapped;
        return fallbackLang;
    }

    static void WaitForStableInput(string path)
    {
        long prev = -1;
        int stable = 0;
        int waited = 0;
        while (waited < 30000)
        {
            try
            {
                if (File.Exists(path))
                {
                    long len = new FileInfo(path).Length;
                    if (len > 0 && len == prev)
                    {
                        stable++;
                        if (stable >= 2) return;
                    }
                    else
                    {
                        stable = 0;
                        prev = len;
                    }
                }
            }
            catch { }
            Thread.Sleep(250);
            waited += 250;
        }
    }

    static bool TryCopyShared(string src, string dst, out string err)
    {
        err = null;
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                using (var inFs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var outFs = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    inFs.CopyTo(outFs);
                }
                return true;
            }
            catch (Exception ex)
            {
                err = ex.Message;
                Thread.Sleep(500);
            }
        }
        return false;
    }

    static void WriteUtf8WithBom(string srcPath, string dstPath)
    {
        string content = File.ReadAllText(srcPath, Encoding.UTF8);
        File.WriteAllText(dstPath, content, new UTF8Encoding(true));
    }

    static List<string> SplitCommandLineArgs(string line)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(line)) return list;
        var cur = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (cur.Length > 0) { list.Add(cur.ToString()); cur.Clear(); }
            }
            else
            {
                cur.Append(c);
            }
        }
        if (cur.Length > 0) list.Add(cur.ToString());
        return list;
    }

    static List<string> FilterWordSrtExtraArgs(List<string> args)
    {
        var filtered = new List<string>();
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (a.Equals("-sp", StringComparison.OrdinalIgnoreCase)
                || a.Equals("--split-on-punct", StringComparison.OrdinalIgnoreCase)
                || a.StartsWith("--split-on-punct=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (a.Equals("-ml", StringComparison.OrdinalIgnoreCase)
                || a.Equals("--max-len", StringComparison.OrdinalIgnoreCase)
                || a.Equals("--flush-after", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Count) i++;
                continue;
            }
            if (a.StartsWith("-ml=", StringComparison.OrdinalIgnoreCase)
                || a.StartsWith("--max-len=", StringComparison.OrdinalIgnoreCase)
                || a.StartsWith("--flush-after=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            filtered.Add(a);
        }
        return filtered;
    }

    sealed class CrispJsonParser
    {
        readonly string _s;
        int _pos;

        public CrispJsonParser(string s)
        {
            _s = s ?? "";
            _pos = 0;
        }

        public object Parse()
        {
            SkipWs();
            if (_pos >= _s.Length) return null;
            return ParseValue();
        }

        void SkipWs()
        {
            while (_pos < _s.Length)
            {
                char c = _s[_pos];
                if (c == ' ' || c == '\t' || c == '\r' || c == '\n') _pos++;
                else break;
            }
        }

        object ParseValue()
        {
            SkipWs();
            if (_pos >= _s.Length) return null;
            char c = _s[_pos];
            if (c == '{') return ParseObject();
            if (c == '[') return ParseArray();
            if (c == '"') return ParseString();
            if (c == 't' && MatchLiteral("true")) return true;
            if (c == 'f' && MatchLiteral("false")) return false;
            if (c == 'n' && MatchLiteral("null")) return null;
            if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber();
            throw new FormatException("Unexpected JSON char '" + c + "' at " + _pos);
        }

        bool MatchLiteral(string lit)
        {
            if (_pos + lit.Length > _s.Length) return false;
            if (string.CompareOrdinal(_s, _pos, lit, 0, lit.Length) != 0) return false;
            _pos += lit.Length;
            return true;
        }

        Dictionary<string, object> ParseObject()
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal);
            _pos++; // '{'
            SkipWs();
            if (_pos < _s.Length && _s[_pos] == '}') { _pos++; return dict; }
            while (_pos < _s.Length)
            {
                SkipWs();
                if (_pos >= _s.Length || _s[_pos] != '"') throw new FormatException("Expected JSON key at " + _pos);
                string key = ParseString();
                SkipWs();
                if (_pos >= _s.Length || _s[_pos] != ':') throw new FormatException("Expected ':' at " + _pos);
                _pos++;
                object val = ParseValue();
                dict[key] = val;
                SkipWs();
                if (_pos < _s.Length && _s[_pos] == ',') { _pos++; continue; }
                if (_pos < _s.Length && _s[_pos] == '}') { _pos++; break; }
                throw new FormatException("Expected ',' or '}' at " + _pos);
            }
            return dict;
        }

        List<object> ParseArray()
        {
            var list = new List<object>();
            _pos++; // '['
            SkipWs();
            if (_pos < _s.Length && _s[_pos] == ']') { _pos++; return list; }
            while (_pos < _s.Length)
            {
                object val = ParseValue();
                list.Add(val);
                SkipWs();
                if (_pos < _s.Length && _s[_pos] == ',') { _pos++; continue; }
                if (_pos < _s.Length && _s[_pos] == ']') { _pos++; break; }
                throw new FormatException("Expected ',' or ']' at " + _pos);
            }
            return list;
        }

        string ParseString()
        {
            _pos++; // '"'
            var sb = new StringBuilder();
            while (_pos < _s.Length)
            {
                char c = _s[_pos++];
                if (c == '"') return sb.ToString();
                if (c == '\\')
                {
                    if (_pos >= _s.Length) break;
                    char esc = _s[_pos++];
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
                            if (_pos + 4 <= _s.Length)
                            {
                                int code;
                                if (int.TryParse(_s.Substring(_pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                                {
                                    sb.Append((char)code);
                                    _pos += 4;
                                }
                            }
                            break;
                        default: sb.Append(esc); break;
                    }
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }

        double ParseNumber()
        {
            int start = _pos;
            while (_pos < _s.Length)
            {
                char c = _s[_pos];
                if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') _pos++;
                else break;
            }
            double val;
            if (double.TryParse(_s.Substring(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out val))
            {
                return val;
            }
            return 0.0;
        }
    }

    sealed class TimedToken
    {
        public int From;
        public int To;
        public string Text;
        public bool SpaceBefore;
        public bool EndsSentence;
        public bool EndsClause;
    }

    sealed class SrtCue
    {
        public int Start;
        public int End;
        public string Text;
    }

    static string GetJsonStr(Dictionary<string, object> obj, string key)
    {
        object v;
        if (obj != null && obj.TryGetValue(key, out v) && v is string) return (string)v;
        return "";
    }

    static Dictionary<string, object> GetJsonObj(Dictionary<string, object> obj, string key)
    {
        object v;
        if (obj != null && obj.TryGetValue(key, out v)) return v as Dictionary<string, object>;
        return null;
    }

    static List<object> GetJsonArr(Dictionary<string, object> obj, string key)
    {
        object v;
        if (obj != null && obj.TryGetValue(key, out v)) return v as List<object>;
        return null;
    }

    static int GetJsonInt(Dictionary<string, object> obj, string key, int def)
    {
        object v;
        if (obj != null && obj.TryGetValue(key, out v) && v is double) return (int)Math.Round((double)v);
        return def;
    }

    static bool IsCjkChar(char c)
    {
        return (c >= '\u3040' && c <= '\u30FF')
            || (c >= '\u3400' && c <= '\u4DBF')
            || (c >= '\u4E00' && c <= '\u9FFF')
            || (c >= '\uAC00' && c <= '\uD7AF')
            || (c >= '\u3000' && c <= '\u303F')
            || (c >= '\uFF00' && c <= '\uFFEF');
    }

    static bool IsClosingOrPunctAttachChar(char c)
    {
        return c == '\u3002' || c == '\u3001' || c == '\uFF1F' || c == '\uFF01'
            || c == '.' || c == ',' || c == '?' || c == '!'
            || c == ';' || c == ':' || c == '\u2026'
            || c == '\u300D' || c == '\u300F' || c == '\u201D' || c == '\u2019'
            || c == ')' || c == ']' || c == '\uFF09'
            || c == '\uFF0C' || c == '\uFF1B' || c == '\uFF1A';
    }

    static bool IsTrailingWrapperChar(char c)
    {
        return c == '\u300D' || c == '\u300F' || c == '\u201D' || c == '\u2019'
            || c == ')' || c == ']' || c == '\uFF09' || c == '"' || c == '\'';
    }

    static readonly HashSet<string> CommonAbbreviations = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Mr", "Mrs", "Ms", "Dr", "Prof", "St", "Jr", "Sr", "vs", "etc", "e.g", "i.e"
    };

    static void UpdatePunctFlags(TimedToken tok)
    {
        tok.EndsSentence = false;
        tok.EndsClause = false;
        if (string.IsNullOrEmpty(tok.Text)) return;

        int idx = tok.Text.Length - 1;
        while (idx >= 0 && (char.IsWhiteSpace(tok.Text[idx]) || IsTrailingWrapperChar(tok.Text[idx])))
        {
            idx--;
        }
        if (idx < 0) return;

        char last = tok.Text[idx];
        if (last == '\u3002' || last == '\uFF01' || last == '\uFF1F' || last == '!' || last == '?' || last == '\u2026')
        {
            tok.EndsSentence = true;
        }
        else if (last == '.')
        {
            string core = tok.Text.Substring(0, idx).Trim();
            int ws = core.LastIndexOfAny(new[] { ' ', '\t' });
            if (ws >= 0) core = core.Substring(ws + 1);
            if (!CommonAbbreviations.Contains(core) && !(core.Length == 1 && char.IsUpper(core[0])))
            {
                tok.EndsSentence = true;
            }
        }
        else if (last == ',' || last == ';' || last == ':' || last == '\u3001' || last == '\uFF0C' || last == '\uFF1B' || last == '\uFF1A')
        {
            tok.EndsClause = true;
        }
    }

    static int FindWordInText(string segText, int startIndex, string wordText)
    {
        if (string.IsNullOrEmpty(wordText) || startIndex >= segText.Length) return -1;
        int searchLen = Math.Min(segText.Length - startIndex, Math.Max(24, wordText.Length + 16));
        int pos = segText.IndexOf(wordText, startIndex, searchLen, StringComparison.Ordinal);
        if (pos >= 0) return pos;
        return segText.IndexOf(wordText, startIndex, searchLen, StringComparison.OrdinalIgnoreCase);
    }

    static int GetEffectiveMaxChars(string segText, int maxLineChars)
    {
        if (string.IsNullOrEmpty(segText)) return maxLineChars;
        int cjkCount = 0;
        int spaceCount = 0;
        for (int i = 0; i < segText.Length; i++)
        {
            char c = segText[i];
            if (c == ' ') spaceCount++;
            else if (IsCjkChar(c)) cjkCount++;
        }
        double cjkRatio = (double)cjkCount / segText.Length;
        double spaceRatio = (double)spaceCount / segText.Length;
        if (cjkRatio > 0.3 && spaceRatio < 0.05)
        {
            return Math.Min(maxLineChars, 38);
        }
        return maxLineChars;
    }

    static string FormatSrtTimestamp(int ms)
    {
        if (ms < 0) ms = 0;
        int hours = ms / 3600000;
        int rem = ms % 3600000;
        int mins = rem / 60000;
        rem %= 60000;
        int secs = rem / 1000;
        int millis = rem % 1000;
        return string.Format(CultureInfo.InvariantCulture, "{0:D2}:{1:D2}:{2:D2},{3:D3}", hours, mins, secs, millis);
    }

    static bool IsAllDigitsStr(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length; i++)
        {
            if (!char.IsDigit(s[i])) return false;
        }
        return true;
    }

    static string StripRepetitionLoops(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < 6) return text ?? "";

        var sb = new StringBuilder(text.Length);
        int n = text.Length;
        bool strippedAny = false;
        int i = 0;

        while (i < n)
        {
            int skipTo = -1;
            int maxUnit = Math.Min(16, (n - i) / 5);

            for (int len = 1; len <= maxUnit; len++)
            {
                if (text[i] != text[i + len]) continue;

                int minReps = (len == 1) ? 6 : 5;
                if (i + len * minReps > n) continue;

                bool allDigits = true;
                for (int d = 0; d < len; d++)
                {
                    if (!char.IsDigit(text[i + d])) { allDigits = false; break; }
                }
                if (allDigits) continue;

                int reps = 1;
                int pos = i + len;
                while (pos + len <= n)
                {
                    bool eq = true;
                    for (int k = 0; k < len; k++)
                    {
                        if (text[i + k] != text[pos + k]) { eq = false; break; }
                    }
                    if (!eq) break;
                    reps++;
                    pos += len;
                }

                if (reps >= minReps)
                {
                    if (len > 1 && pos < n)
                    {
                        int prefixLen = 0;
                        while (prefixLen < len - 1 && pos + prefixLen < n && text[i + prefixLen] == text[pos + prefixLen])
                        {
                            prefixLen++;
                        }
                        if (prefixLen > 0)
                        {
                            int afterPrefix = pos + prefixLen;
                            if (afterPrefix == n || char.IsWhiteSpace(text[afterPrefix]) || IsClosingOrPunctAttachChar(text[afterPrefix]))
                            {
                                pos = afterPrefix;
                            }
                        }
                    }
                    skipTo = pos;
                    break;
                }
            }

            if (skipTo > i)
            {
                strippedAny = true;
                i = skipTo;
                while (i < n && (text[i] == ' ' || text[i] == ',' || text[i] == '\u3001' || text[i] == '\uFF0C'))
                {
                    i++;
                }
            }
            else
            {
                sb.Append(text[i]);
                i++;
            }
        }

        string res = sb.ToString().Trim();
        if (strippedAny)
        {
            res = res.TrimEnd(' ', ',', '\u3001', '\uFF0C');
        }
        return res;
    }

    static List<TimedToken> StripRepeatingTokenRuns(List<TimedToken> tokens)
    {
        if (tokens == null || tokens.Count < 5) return tokens;
        var kept = new List<TimedToken>(tokens.Count);
        int i = 0;
        while (i < tokens.Count)
        {
            string key = (tokens[i].Text ?? "").Trim();
            if (key.Length == 0 || IsAllDigitsStr(key))
            {
                kept.Add(tokens[i]);
                i++;
                continue;
            }
            int j = i + 1;
            while (j < tokens.Count && string.Equals((tokens[j].Text ?? "").Trim(), key, StringComparison.Ordinal))
            {
                j++;
            }
            int runLen = j - i;
            int minRun = (key.Length == 1) ? 6 : 5;
            if (runLen < minRun)
            {
                for (int k = i; k < j; k++) kept.Add(tokens[k]);
            }
            i = j;
        }
        return kept;
    }

    static void AppendSplitFallbackCues(List<SrtCue> cues, int segFrom, int segTo, string segText, int maxLineChars)
    {
        if (string.IsNullOrWhiteSpace(segText)) return;
        string rawClean = Regex.Replace(segText.Trim(), @"\s+", " ").Trim();
        if (rawClean.Length == 0) return;

        int origLen = rawClean.Length;
        string clean = StripRepetitionLoops(rawClean);
        if (clean.Length == 0) return;

        if (clean.Length < origLen / 2)
        {
            segTo = Math.Min(segTo, segFrom + Math.Max(1500, clean.Length * 250));
            if (segTo < segFrom + 50) segTo = segFrom + 50;
        }

        int limit = Math.Max(8, GetEffectiveMaxChars(clean, maxLineChars));
        if (clean.Length <= limit)
        {
            cues.Add(new SrtCue { Start = segFrom, End = Math.Max(segFrom + 50, segTo), Text = clean });
            return;
        }

        var parts = new List<string>();
        int idx = 0;
        while (idx < clean.Length)
        {
            while (idx < clean.Length && clean[idx] == ' ') idx++;
            if (idx >= clean.Length) break;

            int remaining = clean.Length - idx;
            if (remaining <= limit)
            {
                string tail = clean.Substring(idx).Trim();
                if (tail.Length > 0) parts.Add(tail);
                break;
            }

            int maxEnd = idx + limit;
            int minSentIdx = idx + Math.Max(4, limit / 4);
            int splitEnd = -1;

            for (int p = maxEnd - 1; p >= minSentIdx; p--)
            {
                char ch = clean[p];
                bool isSent = (ch == '\u3002' || ch == '\uFF01' || ch == '\uFF1F' || ch == '!' || ch == '?' || ch == '\u2026');
                if (!isSent && ch == '.')
                {
                    bool prevDigit = (p > idx && char.IsDigit(clean[p - 1]));
                    bool nextDigit = (p + 1 < clean.Length && char.IsDigit(clean[p + 1]));
                    if (!(prevDigit && nextDigit)) isSent = true;
                }
                if (isSent)
                {
                    int e = p + 1;
                    while (e < maxEnd && IsTrailingWrapperChar(clean[e])) e++;
                    splitEnd = e;
                    break;
                }
            }

            if (splitEnd < 0)
            {
                int minClauseIdx = idx + Math.Max(4, limit / 3);
                for (int p = maxEnd - 1; p >= minClauseIdx; p--)
                {
                    char ch = clean[p];
                    if (ch == '\u3001' || ch == ',' || ch == ';' || ch == ':'
                        || ch == '\uFF0C' || ch == '\uFF1B' || ch == '\uFF1A')
                    {
                        splitEnd = p + 1;
                        break;
                    }
                    if (ch == ' ')
                    {
                        splitEnd = p;
                        break;
                    }
                }
            }

            if (splitEnd <= idx) splitEnd = maxEnd;
            string piece = clean.Substring(idx, splitEnd - idx).Trim();
            if (piece.Length > 0) parts.Add(piece);
            idx = splitEnd;
        }

        if (parts.Count == 0) return;

        int totalWeight = 0;
        for (int i = 0; i < parts.Count; i++) totalWeight += Math.Max(1, parts[i].Length);
        int totalMs = Math.Max(parts.Count * 50, segTo - segFrom);
        int accWeight = 0;
        int prevEnd = segFrom;

        for (int i = 0; i < parts.Count; i++)
        {
            int rawStart = segFrom + (int)Math.Round((double)totalMs * accWeight / totalWeight);
            int pStart = (i == 0) ? segFrom : Math.Max(prevEnd, rawStart);
            accWeight += Math.Max(1, parts[i].Length);
            int rawEnd = (i == parts.Count - 1)
                ? Math.Max(pStart + 50, segTo)
                : segFrom + (int)Math.Round((double)totalMs * accWeight / totalWeight);
            int pEnd = Math.Max(pStart + 50, rawEnd);
            cues.Add(new SrtCue { Start = pStart, End = pEnd, Text = parts[i] });
            prevEnd = pEnd;
        }
    }

    static void AppendCueWithSafety(List<SrtCue> cues, int start, int end, string text, int effectiveMaxChars, int maxLineChars)
    {
        text = StripRepetitionLoops(text);
        if (string.IsNullOrEmpty(text)) return;
        if (text.Length > effectiveMaxChars * 2)
        {
            AppendSplitFallbackCues(cues, start, end, text, maxLineChars);
        }
        else
        {
            cues.Add(new SrtCue { Start = start, End = Math.Max(start, end), Text = text });
        }
    }

    static List<SrtCue> BuildCuesFromCrispJson(string jsonPath, int maxLineChars, int pauseSplitMs, int maxCueMs)
    {
        string jsonText = File.ReadAllText(jsonPath, Encoding.UTF8);
        var root = new CrispJsonParser(jsonText).Parse() as Dictionary<string, object>;
        var transcription = GetJsonArr(root, "transcription");
        if (transcription == null || transcription.Count == 0) return new List<SrtCue>();

        var cues = new List<SrtCue>();

        foreach (object itemObj in transcription)
        {
            var seg = itemObj as Dictionary<string, object>;
            if (seg == null) continue;

            string segText = GetJsonStr(seg, "text").Trim();
            var segOffsets = GetJsonObj(seg, "offsets");
            int segFrom = Math.Max(0, GetJsonInt(segOffsets, "from", 0));
            int segTo = Math.Max(segFrom, GetJsonInt(segOffsets, "to", segFrom));
            var words = GetJsonArr(seg, "words");

            if (words == null || words.Count == 0)
            {
                AppendSplitFallbackCues(cues, segFrom, segTo, segText, maxLineChars);
                continue;
            }

            var tokens = new List<TimedToken>(words.Count);
            int ti = 0;

            foreach (object wObj in words)
            {
                var w = wObj as Dictionary<string, object>;
                if (w == null) continue;

                string rawWord = GetJsonStr(w, "text");
                string wordTrim = rawWord.Trim();
                if (wordTrim.Length == 0) continue;

                var wOffsets = GetJsonObj(w, "offsets");
                int wFrom = Math.Max(0, GetJsonInt(wOffsets, "from", segFrom));
                int wTo = Math.Max(wFrom, GetJsonInt(wOffsets, "to", wFrom));

                bool spaceBefore = false;
                string tokText = wordTrim;

                int pos = FindWordInText(segText, ti, wordTrim);
                if (pos >= 0)
                {
                    string gap = segText.Substring(ti, pos - ti);
                    int attachLen = 0;
                    while (attachLen < gap.Length && IsClosingOrPunctAttachChar(gap[attachLen]))
                    {
                        attachLen++;
                    }
                    if (attachLen > 0 && tokens.Count > 0)
                    {
                        TimedToken prevTok = tokens[tokens.Count - 1];
                        prevTok.Text += gap.Substring(0, attachLen);
                        UpdatePunctFlags(prevTok);
                    }

                    string remGap = gap.Substring(attachLen);
                    if (remGap.Length > 0 && char.IsWhiteSpace(remGap[0]))
                    {
                        spaceBefore = (tokens.Count > 0);
                    }
                    string matchedSlice = segText.Substring(pos, wordTrim.Length);
                    tokText = remGap.TrimStart() + matchedSlice;
                    ti = pos + wordTrim.Length;
                }
                else
                {
                    if (tokens.Count > 0)
                    {
                        string prevText = tokens[tokens.Count - 1].Text;
                        char prevChar = prevText.Length > 0 ? prevText[prevText.Length - 1] : '\0';
                        char curChar = wordTrim[0];
                        if ((rawWord.Length > 0 && char.IsWhiteSpace(rawWord[0]))
                            || (!IsCjkChar(prevChar) && !IsCjkChar(curChar)))
                        {
                            spaceBefore = true;
                        }
                    }
                }

                var tok = new TimedToken
                {
                    From = wFrom,
                    To = wTo,
                    Text = tokText,
                    SpaceBefore = spaceBefore
                };
                UpdatePunctFlags(tok);
                tokens.Add(tok);
            }

            if (ti < segText.Length && tokens.Count > 0)
            {
                string leftover = segText.Substring(ti).TrimEnd();
                if (leftover.Length > 0 && leftover.Length <= 8)
                {
                    TimedToken lastTok = tokens[tokens.Count - 1];
                    lastTok.Text += leftover;
                    UpdatePunctFlags(lastTok);
                }
            }

            if (tokens.Count == 0)
            {
                AppendSplitFallbackCues(cues, segFrom, segTo, segText, maxLineChars);
                continue;
            }

            tokens = StripRepeatingTokenRuns(tokens);
            if (tokens.Count == 0)
            {
                continue;
            }

            int effectiveMaxChars = GetEffectiveMaxChars(segText, maxLineChars);
            var cueBuf = new StringBuilder();
            int cueStart = 0;
            int cueEnd = 0;
            TimedToken prevInCue = null;

            for (int i = 0; i < tokens.Count; i++)
            {
                TimedToken tok = tokens[i];
                if (prevInCue != null)
                {
                    int gapMs = tok.From - prevInCue.To;
                    int addLen = (tok.SpaceBefore ? 1 : 0) + tok.Text.Length;
                    bool isDecimal = prevInCue.Text.EndsWith(".", StringComparison.Ordinal)
                        && tok.Text.Length > 0 && char.IsDigit(tok.Text[0]);

                    bool flush = false;
                    if (gapMs >= pauseSplitMs) flush = true;
                    else if (prevInCue.EndsSentence && !isDecimal) flush = true;
                    else if (prevInCue.EndsClause && cueBuf.Length >= effectiveMaxChars / 2) flush = true;
                    else if (cueBuf.Length + addLen > effectiveMaxChars) flush = true;
                    else if ((tok.To - cueStart) > maxCueMs) flush = true;
                    else if ((prevInCue.To - cueStart) >= 3500 && gapMs >= 250) flush = true;

                    if (flush)
                    {
                        string finished = cueBuf.ToString().Trim();
                        AppendCueWithSafety(cues, cueStart, cueEnd, finished, effectiveMaxChars, maxLineChars);
                        cueBuf.Clear();
                        prevInCue = null;
                    }
                }

                if (prevInCue == null)
                {
                    cueStart = tok.From;
                    cueEnd = tok.To;
                }
                else
                {
                    if (tok.SpaceBefore) cueBuf.Append(' ');
                    if (tok.To > cueEnd) cueEnd = tok.To;
                }
                cueBuf.Append(tok.Text);
                prevInCue = tok;
            }

            if (prevInCue != null && cueBuf.Length > 0)
            {
                string finished = cueBuf.ToString().Trim();
                AppendCueWithSafety(cues, cueStart, cueEnd, finished, effectiveMaxChars, maxLineChars);
            }
        }

        if (cues.Count == 0) return cues;

        cues.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 0; i < cues.Count; i++)
        {
            if (i > 0 && cues[i].Start < cues[i - 1].Start)
            {
                cues[i].Start = cues[i - 1].Start;
            }
            int minEnd = cues[i].Start + 100;
            int padEnd = Math.Max(cues[i].End + 150, cues[i].Start + 600);
            if (padEnd < minEnd) padEnd = minEnd;

            if (i + 1 < cues.Count)
            {
                int maxAllowed = cues[i + 1].Start - 20;
                if (maxAllowed >= cues[i].Start + 50)
                {
                    if (padEnd > maxAllowed) padEnd = maxAllowed;
                }
                else
                {
                    padEnd = Math.Max(cues[i].End, cues[i].Start + 50);
                    if (padEnd > cues[i + 1].Start) padEnd = cues[i + 1].Start;
                }
            }
            cues[i].End = Math.Max(cues[i].Start + 50, Math.Max(cues[i].End, padEnd));
            if (i + 1 < cues.Count && cues[i].End > cues[i + 1].Start)
            {
                cues[i].End = Math.Max(cues[i].Start, cues[i + 1].Start - 20);
            }
        }

        return cues;
    }

    static string FormatSrt(List<SrtCue> cues)
    {
        if (cues == null || cues.Count == 0) return "";
        var srt = new StringBuilder();
        for (int i = 0; i < cues.Count; i++)
        {
            srt.Append(i + 1).Append("\r\n");
            srt.Append(FormatSrtTimestamp(cues[i].Start))
               .Append(" --> ")
               .Append(FormatSrtTimestamp(cues[i].End))
               .Append("\r\n");
            srt.Append(cues[i].Text).Append("\r\n\r\n");
        }
        return srt.ToString();
    }

    static int ParseSrtTimestampMs(string ts)
    {
        if (string.IsNullOrWhiteSpace(ts)) return 0;
        var m = Regex.Match(ts.Trim(), @"^(\d+):(\d{2}):(\d{2})[,.](\d{1,3})$");
        if (!m.Success) return 0;
        int h = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        int min = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        int s = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        int ms = int.Parse(m.Groups[4].Value.PadRight(3, '0'), CultureInfo.InvariantCulture);
        return ((h * 60 + min) * 60 + s) * 1000 + ms;
    }

    static List<SrtCue> ParseSrtFile(string srtPath)
    {
        var cues = new List<SrtCue>();
        string content = File.ReadAllText(srtPath, Encoding.UTF8);
        string[] blocks = Regex.Split(content.Replace("\r\n", "\n"), @"\n{2,}");
        foreach (string rawBlock in blocks)
        {
            string block = rawBlock.Trim();
            if (block.Length == 0) continue;
            string[] lines = block.Split('\n');
            int tsIdx = -1;
            for (int i = 0; i < lines.Length && i < 3; i++)
            {
                if (lines[i].Contains("-->")) { tsIdx = i; break; }
            }
            if (tsIdx < 0) continue;
            string[] parts = lines[tsIdx].Split(new[] { "-->" }, StringSplitOptions.None);
            if (parts.Length < 2) continue;
            int start = ParseSrtTimestampMs(parts[0]);
            int end = ParseSrtTimestampMs(parts[1].Trim().Split(' ')[0]);
            var textSb = new StringBuilder();
            for (int i = tsIdx + 1; i < lines.Length; i++)
            {
                if (textSb.Length > 0) textSb.Append("\n");
                textSb.Append(lines[i].TrimEnd());
            }
            string txt = textSb.ToString().Trim();
            if (txt.Length > 0)
            {
                cues.Add(new SrtCue { Start = start, End = Math.Max(start + 50, end), Text = txt });
            }
        }
        return cues;
    }

    sealed class OpenAiTranslateConfig
    {
        public string ChatUrl;
        public string ModelsUrl;
        public string Model;
        public string ApiKey;
        public bool DisableThinking;
    }

    static void NormalizeOpenAiUrls(string rawInput, out string chatUrl, out string modelsUrl)
    {
        chatUrl = "";
        modelsUrl = "";
        if (string.IsNullOrWhiteSpace(rawInput)) return;

        string u = rawInput.Trim();
        int pipe = u.IndexOf('|');
        if (pipe > 0) u = u.Substring(0, pipe).Trim();
        u = u.TrimEnd('/');
        if (u.Length == 0) return;

        if (!u.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !u.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            u = "http://" + u;
        }

        if (u.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            chatUrl = u;
            string b = u.Substring(0, u.Length - "/chat/completions".Length);
            modelsUrl = b + "/models";
        }
        else if (u.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            chatUrl = u + "/chat/completions";
            modelsUrl = u + "/models";
        }
        else
        {
            chatUrl = u + "/v1/chat/completions";
            modelsUrl = u + "/v1/models";
        }
    }

    static OpenAiTranslateConfig LoadOpenAiConfig(Dictionary<string, string> cfg)
    {
        string url = GetCfg(cfg, "translate_api_url", "");
        string model = GetCfg(cfg, "translate_api_model", "");
        string apiKey = GetCfg(cfg, "translate_api_key", "");
        string disThink = GetCfg(cfg, "translate_disable_thinking", "");

        if (string.IsNullOrEmpty(url))
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string[] iniCandidates = new[]
            {
                Path.Combine(appData, @"PotPlayer64\openai-translate.ini"),
                Path.Combine(appData, @"PotPlayerMini64\openai-translate.ini"),
                Path.Combine(ProgramDataDir, "openai-translate.ini"),
                Path.Combine(LocalAppDataDir, "openai-translate.ini")
            };
            foreach (string iniPath in iniCandidates)
            {
                if (!File.Exists(iniPath)) continue;
                try
                {
                    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (string rawLine in File.ReadAllLines(iniPath, Encoding.UTF8))
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        map[line.Substring(0, eq).Trim()] = line.Substring(eq + 1).Trim();
                    }
                    string fUrl;
                    if (map.TryGetValue("url", out fUrl) && !string.IsNullOrEmpty(fUrl))
                    {
                        url = fUrl;
                        string v;
                        if (string.IsNullOrEmpty(model) && map.TryGetValue("model", out v)) model = v;
                        if (string.IsNullOrEmpty(apiKey) && map.TryGetValue("api_key", out v)) apiKey = v;
                        if (string.IsNullOrEmpty(disThink) && map.TryGetValue("disable_thinking", out v)) disThink = v;
                        break;
                    }
                }
                catch { }
            }
        }

        string chatUrl, modelsUrl;
        NormalizeOpenAiUrls(url, out chatUrl, out modelsUrl);
        bool disableThinking = true;
        if (!string.IsNullOrEmpty(disThink))
        {
            disableThinking = disThink.Equals("true", StringComparison.OrdinalIgnoreCase)
                || disThink.Equals("1", StringComparison.OrdinalIgnoreCase)
                || disThink.Equals("yes", StringComparison.OrdinalIgnoreCase);
        }

        return new OpenAiTranslateConfig
        {
            ChatUrl = chatUrl,
            ModelsUrl = modelsUrl,
            Model = model ?? "",
            ApiKey = apiKey ?? "",
            DisableThinking = disableThinking
        };
    }

    static string NormalizeTargetLangCode(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "ko";
        string t = raw.Trim().ToLowerInvariant();
        if (t == "ko" || t == "kor" || t == "korean" || t == "한국어") return "ko";
        if (t == "ja" || t == "jpn" || t == "japanese" || t == "일본어" || t == "日本語") return "ja";
        if (t == "en" || t == "eng" || t == "english" || t == "영어") return "en";
        if (t == "zh" || t == "zho" || t == "chinese" || t == "중국어" || t == "中文") return "zh";
        return t;
    }

    static string TargetLangEnglishName(string iso)
    {
        if (iso == "ko") return "Korean";
        if (iso == "ja") return "Japanese";
        if (iso == "en") return "English";
        if (iso == "zh") return "Chinese";
        return iso;
    }

    static bool IsAlreadyTargetLanguage(List<SrtCue> cues, string targetIso)
    {
        int totalLetters = 0;
        int hangul = 0;
        int kana = 0;
        int asciiLatin = 0;
        int nonAsciiLetter = 0;

        foreach (SrtCue c in cues)
        {
            if (string.IsNullOrEmpty(c.Text)) continue;
            for (int i = 0; i < c.Text.Length; i++)
            {
                char ch = c.Text[i];
                if (!char.IsLetter(ch)) continue;
                totalLetters++;
                if (ch >= '\uAC00' && ch <= '\uD7AF') hangul++;
                else if (ch >= '\u3040' && ch <= '\u30FF') kana++;
                else if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')) asciiLatin++;
                else nonAsciiLetter++;
            }
        }
        if (totalLetters < 10) return false;

        if (targetIso == "ko") return ((double)hangul / totalLetters) >= 0.45;
        if (targetIso == "ja") return ((double)kana / totalLetters) >= 0.25;
        if (targetIso == "en") return ((double)asciiLatin / totalLetters) >= 0.85 && ((double)nonAsciiLetter / totalLetters) < 0.05;
        return false;
    }

    static string JsonEscape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 16);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:X4}", (int)c);
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    static string CleanTranslationOutput(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string res = Regex.Replace(text, @"<think>[\s\S]*?</think>", "", RegexOptions.IgnoreCase);
        res = Regex.Replace(res, @"<think>[\s\S]*$", "", RegexOptions.IgnoreCase);
        res = res.Replace("<|plamo:tag|>", "").Replace("<|plamo:bos|>", "").Replace("[end of text]", "");
        return res.Trim();
    }

    static string HttpGetJson(string url, string apiKey, int timeoutMs, out int httpStatus)
    {
        httpStatus = 0;
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "GET";
        req.Timeout = timeoutMs;
        req.ReadWriteTimeout = timeoutMs;
        req.UserAgent = "PotPlayer-Cohere-Transcribe2/1.0";
        if (!string.IsNullOrEmpty(apiKey))
        {
            req.Headers["Authorization"] = "Bearer " + apiKey;
        }
        try
        {
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                httpStatus = (int)resp.StatusCode;
                return reader.ReadToEnd();
            }
        }
        catch (WebException ex)
        {
            if (ex.Response != null)
            {
                using (var errResp = (HttpWebResponse)ex.Response)
                {
                    httpStatus = (int)errResp.StatusCode;
                    try
                    {
                        using (var reader = new StreamReader(errResp.GetResponseStream(), Encoding.UTF8))
                        {
                            return reader.ReadToEnd();
                        }
                    }
                    catch { }
                }
            }
            return "";
        }
    }

    static string HttpPostJson(string url, string apiKey, string jsonBody, int timeoutMs, out int httpStatus)
    {
        httpStatus = 0;
        byte[] payload = Encoding.UTF8.GetBytes(jsonBody);
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.Method = "POST";
        req.ContentType = "application/json; charset=utf-8";
        req.ContentLength = payload.Length;
        req.Timeout = timeoutMs;
        req.ReadWriteTimeout = timeoutMs;
        req.UserAgent = "PotPlayer-Cohere-Transcribe2/1.0";
        if (!string.IsNullOrEmpty(apiKey))
        {
            req.Headers["Authorization"] = "Bearer " + apiKey;
        }
        try
        {
            using (var reqStream = req.GetRequestStream())
            {
                reqStream.Write(payload, 0, payload.Length);
            }
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                httpStatus = (int)resp.StatusCode;
                return reader.ReadToEnd();
            }
        }
        catch (WebException ex)
        {
            if (ex.Response != null)
            {
                using (var errResp = (HttpWebResponse)ex.Response)
                {
                    httpStatus = (int)errResp.StatusCode;
                    try
                    {
                        using (var reader = new StreamReader(errResp.GetResponseStream(), Encoding.UTF8))
                        {
                            return reader.ReadToEnd();
                        }
                    }
                    catch { }
                }
            }
            return "";
        }
    }

    static bool ProbeLanEndpoint(OpenAiTranslateConfig oai, int timeoutMs)
    {
        if (oai == null || string.IsNullOrEmpty(oai.ChatUrl)) return false;
        int status;
        string body = HttpGetJson(oai.ModelsUrl, oai.ApiKey, timeoutMs, out status);
        if (status >= 200 && status < 300)
        {
            if (string.IsNullOrEmpty(oai.Model) && !string.IsNullOrEmpty(body))
            {
                try
                {
                    var root = new CrispJsonParser(body).Parse() as Dictionary<string, object>;
                    var data = GetJsonArr(root, "data");
                    if (data != null && data.Count > 0)
                    {
                        var first = data[0] as Dictionary<string, object>;
                        string id = GetJsonStr(first, "id");
                        if (!string.IsNullOrEmpty(id)) oai.Model = id;
                    }
                }
                catch { }
            }
            return true;
        }
        return status >= 300 && status < 500;
    }

    static string ExtractChatCompletionText(string json)
    {
        if (string.IsNullOrEmpty(json)) return "";
        try
        {
            var root = new CrispJsonParser(json).Parse() as Dictionary<string, object>;
            var choices = GetJsonArr(root, "choices");
            if (choices == null || choices.Count == 0) return "";
            var first = choices[0] as Dictionary<string, object>;
            var msg = GetJsonObj(first, "message");
            if (msg != null)
            {
                string content = GetJsonStr(msg, "content");
                if (!string.IsNullOrEmpty(content)) return content;
            }
            return GetJsonStr(first, "text");
        }
        catch
        {
            return "";
        }
    }

    static string[] ParseNumberedTranslations(string rawText, int expectedCount)
    {
        var result = new string[expectedCount];
        string cleaned = CleanTranslationOutput(rawText);
        if (string.IsNullOrEmpty(cleaned)) return result;

        if (expectedCount == 1)
        {
            string single = Regex.Replace(cleaned, @"^\s*\[?\d+\]?\s*[.)：:\]、\-]\s*", "");
            single = Regex.Replace(single, @"\s*\r?\n\s*", " ").Trim();
            if (single.Length > 0) result[0] = single;
            return result;
        }

        string[] lines = cleaned.Replace("\r\n", "\n").Split('\n');
        var nonEmpty = new List<string>();
        int matchedCount = 0;

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            nonEmpty.Add(line);

            var m = Regex.Match(line, @"^\s*\[?(\d+)\]?\s*[.)：:\]、\-]\s*(.+)$");
            if (!m.Success) m = Regex.Match(line, @"^\s*\[(\d+)\]\s+(.+)$");
            if (m.Success)
            {
                int idx;
                if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out idx)
                    && idx >= 1 && idx <= expectedCount)
                {
                    string val = m.Groups[2].Value.Trim();
                    if (val.Length > 0 && string.IsNullOrEmpty(result[idx - 1]))
                    {
                        result[idx - 1] = val;
                        matchedCount++;
                    }
                }
            }
        }

        if (matchedCount == 0 && nonEmpty.Count == expectedCount)
        {
            for (int i = 0; i < expectedCount; i++)
            {
                result[i] = nonEmpty[i];
            }
        }
        return result;
    }

    static string FlattenCueText(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return Regex.Replace(s.Trim(), @"\s*\r?\n\s*", " ").Trim();
    }

    static string CallLanChatCompletion(OpenAiTranslateConfig oai, string sysPrompt, string userPrompt, bool withNoThink, out int status)
    {
        string modelPart = string.IsNullOrEmpty(oai.Model) ? "" : "\"model\":\"" + JsonEscape(oai.Model) + "\",";
        string ctkPart = withNoThink ? "\"chat_template_kwargs\":{\"enable_thinking\":false}," : "";
        string jsonBody = "{"
            + modelPart
            + ctkPart
            + "\"temperature\":0.1,"
            + "\"stream\":false,"
            + "\"messages\":["
            + "{\"role\":\"system\",\"content\":\"" + JsonEscape(sysPrompt) + "\"},"
            + "{\"role\":\"user\",\"content\":\"" + JsonEscape(userPrompt) + "\"}"
            + "]}";
        string respJson = HttpPostJson(oai.ChatUrl, oai.ApiKey, jsonBody, 45000, out status);
        if (status >= 200 && status < 300)
        {
            return ExtractChatCompletionText(respJson);
        }
        return "";
    }

    static int TranslateViaLanBatch(
        List<SrtCue> cues, string[] translated, OpenAiTranslateConfig oai,
        string targetIso, int batchSize, int concurrency, out bool lanReachable)
    {
        lanReachable = ProbeLanEndpoint(oai, 2000);
        if (!lanReachable) return 0;

        var pending = new List<int>();
        for (int i = 0; i < cues.Count; i++)
        {
            if (string.IsNullOrEmpty(translated[i])) pending.Add(i);
        }
        if (pending.Count == 0) return 0;

        var batches = new List<List<int>>();
        for (int i = 0; i < pending.Count; i += batchSize)
        {
            int len = Math.Min(batchSize, pending.Count - i);
            batches.Add(pending.GetRange(i, len));
        }

        string tgtName = TargetLangEnglishName(targetIso);
        int useNoThinkFlag = oai.DisableThinking ? 1 : 0;
        int okTotal = 0;
        int netErrors = 0;

        Parallel.For(0, batches.Count, new ParallelOptions { MaxDegreeOfParallelism = concurrency }, bIdx =>
        {
            List<int> chunk = batches[bIdx];
            var sysSb = new StringBuilder();
            sysSb.Append("You are a professional subtitle translator. Translate each numbered line below into natural ")
                 .Append(tgtName)
                 .Append(". Keep the exact [N] index at the start of every line, keep each line concise, preserve tone and meaning. Output ONLY the translated lines in '[N] translation' format with no extra commentary.");

            int firstCueIdx = chunk[0];
            if (firstCueIdx > 0)
            {
                sysSb.Append("\nPrevious dialogue context (do NOT output or translate these):");
                int ctxStart = Math.Max(0, firstCueIdx - 3);
                for (int k = ctxStart; k < firstCueIdx; k++)
                {
                    sysSb.Append("\n- ").Append(FlattenCueText(cues[k].Text));
                }
            }

            var userSb = new StringBuilder();
            for (int j = 0; j < chunk.Count; j++)
            {
                if (j > 0) userSb.Append('\n');
                userSb.Append('[').Append(j + 1).Append("] ").Append(FlattenCueText(cues[chunk[j]].Text));
            }

            bool noThink = (Thread.VolatileRead(ref useNoThinkFlag) == 1);
            int status;
            string raw = CallLanChatCompletion(oai, sysSb.ToString(), userSb.ToString(), noThink, out status);
            if (string.IsNullOrEmpty(raw) && noThink && (status == 400 || status == 422))
            {
                Thread.VolatileWrite(ref useNoThinkFlag, 0);
                raw = CallLanChatCompletion(oai, sysSb.ToString(), userSb.ToString(), false, out status);
            }

            if (status == 0 || status >= 500)
            {
                Interlocked.Increment(ref netErrors);
                return;
            }

            string[] parsed = ParseNumberedTranslations(raw, chunk.Count);
            for (int j = 0; j < chunk.Count; j++)
            {
                if (!string.IsNullOrEmpty(parsed[j]))
                {
                    translated[chunk[j]] = parsed[j];
                    Interlocked.Increment(ref okTotal);
                }
            }
        });

        // Retry any remaining missing individual cues if LAN is responsive
        if (netErrors < batches.Count)
        {
            var missed = new List<int>();
            for (int i = 0; i < cues.Count; i++)
            {
                if (string.IsNullOrEmpty(translated[i])) missed.Add(i);
            }
            if (missed.Count > 0 && missed.Count <= 30)
            {
                Parallel.For(0, missed.Count, new ParallelOptions { MaxDegreeOfParallelism = concurrency }, mIdx =>
                {
                    int idx = missed[mIdx];
                    string sysPrompt = "You are a professional subtitle translator. Translate only the following subtitle line into natural "
                        + tgtName + ". Output ONLY the translation.";
                    bool noThink = (Thread.VolatileRead(ref useNoThinkFlag) == 1);
                    int status;
                    string raw = CallLanChatCompletion(oai, sysPrompt, FlattenCueText(cues[idx].Text), noThink, out status);
                    string clean = CleanTranslationOutput(raw);
                    clean = Regex.Replace(clean, @"^\s*\[?\d+\]?\s*[.)：:\]、\-]\s*", "").Trim();
                    if (!string.IsNullOrEmpty(clean))
                    {
                        translated[idx] = clean;
                        Interlocked.Increment(ref okTotal);
                    }
                });
            }
        }

        return okTotal;
    }

    static string RunLlamaCompletionCli(string llamaExe, string localModel, string promptText, int maxTokens)
    {
        string promptFile = Path.Combine(Path.GetTempPath(), "cohere-plamo-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            File.WriteAllText(promptFile, promptText, new UTF8Encoding(false));
            var argList = new List<string>
            {
                "-m", localModel,
                "-f", promptFile,
                "--no-display-prompt",
                "--single-turn",
                "-no-cnv",
                "-c", "16384",
                "-ngl", "99",
                "-fa", "on",
                "--temp", "0",
                "--no-warmup",
                "-n", maxTokens.ToString(CultureInfo.InvariantCulture),
                "-r", "<|plamo:tag|>",
                "-r", "<|plamo:bos|>",
                "--simple-io"
            };
            string argStr = string.Join(" ", argList.ConvertAll(QuoteArg).ToArray());

            var psi = new ProcessStartInfo
            {
                FileName = llamaExe,
                Arguments = argStr,
                WorkingDirectory = Path.GetDirectoryName(llamaExe),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };

            var outSb = new StringBuilder();
            using (var proc = new Process { StartInfo = psi })
            {
                proc.ErrorDataReceived += (s, e) => { };
                proc.Start();
                proc.BeginErrorReadLine();
                outSb.Append(proc.StandardOutput.ReadToEnd());
                proc.WaitForExit();
                if (proc.ExitCode != 0 && outSb.Length == 0)
                {
                    Log("WARN: llama-completion exit=" + proc.ExitCode);
                }
            }
            return outSb.ToString();
        }
        catch (Exception ex)
        {
            Log("WARN: RunLlamaCompletionCli exception: " + ex.Message);
            return "";
        }
        finally
        {
            try { if (File.Exists(promptFile)) File.Delete(promptFile); } catch { }
        }
    }

    static List<int> CollectUntranslatedIndices(int cueCount, string[] translated)
    {
        var list = new List<int>();
        for (int i = 0; i < cueCount; i++)
        {
            if (string.IsNullOrEmpty(translated[i])) list.Add(i);
        }
        return list;
    }

    static int RunPlamoCliPass(
        List<SrtCue> cues, string[] translated, List<int> pending,
        string llamaExe, string localModel, string targetIso,
        int maxLinesPerChunk, int maxCharsPerChunk, int localConcurrency,
        out int chunkCount)
    {
        var chunks = new List<List<int>>();
        var cur = new List<int>();
        int curChars = 0;
        for (int i = 0; i < pending.Count; i++)
        {
            int cueIdx = pending[i];
            int lineLen = FlattenCueText(cues[cueIdx].Text).Length + 6;
            if (cur.Count > 0 && (cur.Count >= maxLinesPerChunk || curChars + lineLen > maxCharsPerChunk))
            {
                chunks.Add(cur);
                cur = new List<int>();
                curChars = 0;
            }
            cur.Add(cueIdx);
            curChars += lineLen;
        }
        if (cur.Count > 0) chunks.Add(cur);
        chunkCount = chunks.Count;

        int okTotal = 0;
        Parallel.For(0, chunks.Count, new ParallelOptions { MaxDegreeOfParallelism = localConcurrency }, cIdx =>
        {
            List<int> chunk = chunks[cIdx];
            var bodySb = new StringBuilder();
            for (int j = 0; j < chunk.Count; j++)
            {
                if (j > 0) bodySb.Append('\n');
                string line = FlattenCueText(cues[chunk[j]].Text);
                if (chunk.Count == 1) bodySb.Append(line);
                else bodySb.Append(j + 1).Append(". ").Append(line);
            }

            string prompt = "<|plamo:tag|>dataset<|plamo:msg|>translation<|plamo:tag|>input<|plamo:msg|>"
                + bodySb.ToString()
                + "<|plamo:tag|>output<|plamo:key|>lang<|plamo:val|>" + targetIso + "<|plamo:msg|>";
            int maxTokens = Math.Min(8192, Math.Max(512, bodySb.Length * 3));

            string rawOut = RunLlamaCompletionCli(llamaExe, localModel, prompt, maxTokens);
            string[] parsed = ParseNumberedTranslations(rawOut, chunk.Count);
            int chunkOk = 0;
            for (int j = 0; j < chunk.Count; j++)
            {
                if (!string.IsNullOrEmpty(parsed[j]))
                {
                    translated[chunk[j]] = parsed[j];
                    chunkOk++;
                }
            }
            if (chunkOk > 0) Interlocked.Add(ref okTotal, chunkOk);
        });
        return okTotal;
    }

    static int TranslateViaLocalPlamoCli(
        List<SrtCue> cues, string[] translated, string llamaExe, string localModel,
        string targetIso, int localBatchSize, int localConcurrency)
    {
        if (string.IsNullOrEmpty(llamaExe) || !File.Exists(llamaExe)
            || string.IsNullOrEmpty(localModel) || !File.Exists(localModel))
        {
            Log("WARN: Local PLaMo CLI skipped (missing exe=" + llamaExe + " or model=" + localModel + ")");
            return 0;
        }

        List<int> pending = CollectUntranslatedIndices(cues.Count, translated);
        if (pending.Count == 0) return 0;

        int initialChunks;
        int okTotal = RunPlamoCliPass(
            cues, translated, pending, llamaExe, localModel, targetIso,
            localBatchSize, 4500, localConcurrency, out initialChunks);

        List<int> missed = CollectUntranslatedIndices(cues.Count, translated);
        if (missed.Count > 0 && !(initialChunks == 1 && missed.Count == pending.Count))
        {
            int pass1Chunks;
            okTotal += RunPlamoCliPass(
                cues, translated, missed, llamaExe, localModel, targetIso,
                20, 4500, localConcurrency, out pass1Chunks);

            List<int> missed2 = CollectUntranslatedIndices(cues.Count, translated);
            if (missed2.Count > 0 && (missed2.Count < missed.Count || missed2.Count <= 120))
            {
                int pass2Chunks;
                okTotal += RunPlamoCliPass(
                    cues, translated, missed2, llamaExe, localModel, targetIso,
                    5, 4500, localConcurrency, out pass2Chunks);
            }

            List<int> finalMissed = CollectUntranslatedIndices(cues.Count, translated);
            Log("Translate local retry: pass1Missed=" + missed.Count + " -> pass2Missed=" + missed2.Count + " -> finalMissed=" + finalMissed.Count);
        }

        return okTotal;
    }

    static string TranslateCues(List<SrtCue> cues, Dictionary<string, string> cfg)
    {
        if (cues == null || cues.Count == 0) return "none";

        string mode = GetCfg(cfg, "translate_mode", "off").Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(mode) || mode == "off" || mode == "none" || mode == "false")
        {
            return "off";
        }

        string targetIso = NormalizeTargetLangCode(GetCfg(cfg, "translate_target", "ko"));
        if (IsAlreadyTargetLanguage(cues, targetIso))
        {
            return "skipped(already_" + targetIso + ")";
        }

        ServicePointManager.DefaultConnectionLimit = 16;
        ServicePointManager.Expect100Continue = false;

        var sw = Stopwatch.StartNew();
        string[] translated = new string[cues.Count];

        int batchSize = GetCfgInt(cfg, "translate_batch_size", 30, 1, 100);
        int localBatchSize = GetCfgInt(cfg, "translate_local_batch_size", 80, 1, 250);
        int concurrency = GetCfgInt(cfg, "translate_concurrency", 4, 1, 16);
        int localConcurrency = GetCfgInt(cfg, "translate_local_concurrency", 3, 1, 8);
        string layout = GetCfg(cfg, "translate_layout", "translated").Trim().ToLowerInvariant();

        string defaultLlama = PickExisting(
            Path.Combine(ProgramDataDir, @"llama\llama-completion.exe"),
            Path.Combine(LocalAppDataDir, @"llama\llama-completion.exe"),
            Path.Combine(ExeDir, @"llama\llama-completion.exe"));
        string llamaExe = GetCfg(cfg, "translate_llama_exe", defaultLlama);
        string defaultLocalModel = PickExisting(
            Path.Combine(ProgramDataDir, @"models\plamo-3-translate-2b-Q4_K_M.gguf"),
            Path.Combine(LocalAppDataDir, @"models\plamo-3-translate-2b-Q4_K_M.gguf"));
        string localModel = GetCfg(cfg, "translate_local_model", defaultLocalModel);

        int lanCount = 0;
        int localCount = 0;

        if (mode == "lan" || mode == "hybrid")
        {
            OpenAiTranslateConfig oai = LoadOpenAiConfig(cfg);
            bool lanReachable;
            lanCount = TranslateViaLanBatch(cues, translated, oai, targetIso, batchSize, concurrency, out lanReachable);
            if (!lanReachable)
            {
                Log("Translate: LAN endpoint unreachable (" + oai.ChatUrl + ")");
            }
        }

        int remaining = 0;
        for (int i = 0; i < cues.Count; i++)
        {
            if (string.IsNullOrEmpty(translated[i])) remaining++;
        }

        if (remaining > 0 && (mode == "local" || mode == "hybrid"))
        {
            localCount = TranslateViaLocalPlamoCli(cues, translated, llamaExe, localModel, targetIso, localBatchSize, localConcurrency);
        }

        int applied = 0;
        for (int i = 0; i < cues.Count; i++)
        {
            string tr = translated[i];
            if (string.IsNullOrEmpty(tr)) continue;
            applied++;
            string orig = cues[i].Text;
            if (layout == "dual_top")
            {
                cues[i].Text = orig + "\n" + tr;
            }
            else if (layout == "dual_bottom")
            {
                cues[i].Text = tr + "\n" + orig;
            }
            else
            {
                cues[i].Text = tr;
            }
        }

        sw.Stop();
        if (lanCount > 0 && localCount > 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "hybrid(lan={0}+local={1}/{2}, {3}ms)", lanCount, localCount, cues.Count, sw.ElapsedMilliseconds);
        }
        if (lanCount > 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "lan({0}/{1}, {2}ms)", applied, cues.Count, sw.ElapsedMilliseconds);
        }
        if (localCount > 0)
        {
            return string.Format(CultureInfo.InvariantCulture, "local-plamo3-cli({0}/{1}, {2}ms)", applied, cues.Count, sw.ElapsedMilliseconds);
        }
        return string.Format(CultureInfo.InvariantCulture, "failed(0/{0}, {1}ms)", cues.Count, sw.ElapsedMilliseconds);
    }

    static string PickExisting(params string[] paths)
    {
        foreach (string p in paths)
        {
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return p;
        }
        return paths[0];
    }

    static int RunFallback(string fallbackExe, string[] args)
    {
        if (!File.Exists(fallbackExe))
        {
            Console.Error.WriteLine("cohere-shim: fallback_exe not found: " + fallbackExe);
            return 2;
        }

        var psi = new ProcessStartInfo
        {
            FileName = fallbackExe,
            WorkingDirectory = Path.GetDirectoryName(fallbackExe),
            UseShellExecute = false
        };
        var sb = new StringBuilder();
        for (int i = 0; i < args.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(QuoteArg(args[i]));
        }
        psi.Arguments = sb.ToString();
        Log("FALLBACK exec: " + fallbackExe + " " + psi.Arguments);

        using (var p = Process.Start(psi))
        {
            p.WaitForExit();
            Log("FALLBACK exit=" + p.ExitCode);
            return p.ExitCode;
        }
    }

    static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var swTotal = Stopwatch.StartNew();
        var cfg = LoadConfig();
        LogPath = GetCfg(cfg, "log_file", LogPath);

        Log("=== Invoke [" + ShimMarker + "] args (" + args.Length + "): " + string.Join(" ", Array.ConvertAll(args, QuoteArg)));

        if (GetCfgBool(cfg, "use_fallback", false))
        {
            return RunFallback(GetCfg(cfg, "fallback_exe", Path.Combine(ExeDir, "whisper-faster.exe.bak")), args);
        }

        var opts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positionals = new List<string>();
        bool hasHelpOrVersion = false;

        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "-h" || a == "--help" || a == "-V" || a == "--version")
            {
                hasHelpOrVersion = true;
                continue;
            }
            if (a.StartsWith("-"))
            {
                int eq = a.IndexOf('=');
                if (eq > 0)
                {
                    opts[a.Substring(0, eq)] = a.Substring(eq + 1);
                }
                else if (ValuedFlags.Contains(a) && i + 1 < args.Length)
                {
                    opts[a] = args[++i];
                }
                else
                {
                    opts[a] = "true";
                }
            }
            else
            {
                positionals.Add(a);
            }
        }

        if (positionals.Count == 0 && hasHelpOrVersion)
        {
            Console.WriteLine("whisper-faster (" + ShimMarker + ")");
            return 0;
        }

        string inputPath = null;
        foreach (string p in positionals)
        {
            if (p.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) continue;
            int waited = 0;
            while (!File.Exists(p) && waited < 30000) { Thread.Sleep(250); waited += 250; }
            if (File.Exists(p)) { inputPath = p; break; }
        }

        if (string.IsNullOrEmpty(inputPath))
        {
            string msg = "cohere-shim: no valid input audio file found in arguments";
            Log("ERROR: " + msg);
            Console.Error.WriteLine(msg);
            return 2;
        }

        WaitForStableInput(inputPath);

        string outDir = null;
        if (!opts.TryGetValue("--output_dir", out outDir)) opts.TryGetValue("-o", out outDir);
        if (string.IsNullOrWhiteSpace(outDir)) outDir = Path.GetDirectoryName(Path.GetFullPath(inputPath));
        try { Directory.CreateDirectory(outDir); } catch { }

        string rawLang = null;
        if (!opts.TryGetValue("--language", out rawLang)) opts.TryGetValue("-l", out rawLang);
        string defaultLang = GetCfg(cfg, "default_language", "auto");
        string lang = NormalizeLanguage(rawLang, defaultLang);

        string baseName = Path.GetFileNameWithoutExtension(inputPath);
        string targetSrt = Path.Combine(outDir, baseName + ".srt");
        string outBase = Path.Combine(outDir, baseName);

        string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string defaultCrisp = PickExisting(
            Path.Combine(ProgramDataDir, @"crispasr\cuda13\crispasr.exe"),
            Path.Combine(ProgramDataDir, @"crispasr\cuda\crispasr.exe"),
            Path.Combine(ProgramDataDir, @"crispasr\cpu\crispasr.exe"),
            Path.Combine(pf64, @"PotPlayer Cohere Transcribe 2\crispasr\crispasr.exe"),
            Path.Combine(ExeDir, @"crispasr\crispasr.exe"));
        string defaultModel = Path.Combine(ProgramDataDir, @"models\cohere-transcribe-2-q8_0.gguf");
        string defaultVad = PickExisting(
            Path.Combine(pf64, @"PotPlayer Cohere Transcribe 2\models\ggml-silero-v6.3.0.bin"),
            Path.Combine(ProgramDataDir, @"models\ggml-silero-v6.3.0.bin"));

        string crispExe = GetCfg(cfg, "crispasr_exe", defaultCrisp);
        string modelPath = GetCfg(cfg, "model_path", defaultModel);
        string vadModelPath = GetCfg(cfg, "vad_model_path", defaultVad);
        string backend = GetCfg(cfg, "backend", "auto");
        string transcriptMode = GetCfg(cfg, "transcript_mode", "verbatim");
        bool useGpu = GetCfgBool(cfg, "use_gpu", false);
        string batchSize = GetCfg(cfg, "batch_size", useGpu ? "16" : "");
        string defaultThreads = Math.Min(16, Math.Max(4, Environment.ProcessorCount / 2)).ToString();
        string threads = GetCfg(cfg, "threads", defaultThreads);
        bool useVad = GetCfgBool(cfg, "use_vad", true);
        bool useWordSrt = GetCfgBool(cfg, "use_word_srt", true);
        int maxLineChars = GetCfgInt(cfg, "max_line_chars", 70, 16, 200);
        int pauseSplitMs = GetCfgInt(cfg, "pause_split_ms", 550, 150, 5000);
        int maxCueMs = GetCfgInt(cfg, "max_cue_ms", 6500, 1500, 30000);
        string extraArgs = GetCfg(cfg, "extra_args", "-vp 150 -vsd 1500 -vmsd 15 --frequency-penalty 0.2");

        if (!File.Exists(crispExe) || !File.Exists(modelPath))
        {
            string msg = "cohere-shim: missing crispasr_exe or model_path";
            Log("ERROR: " + msg + " crispExe=" + crispExe + " model=" + modelPath);
            Console.Error.WriteLine(msg);
            return 2;
        }

        string tempWav = Path.Combine(Path.GetTempPath(), "cohere-pot-" + Guid.NewGuid().ToString("N") + ".wav");
        string effectiveInput = inputPath;
        bool copiedTemp = false;
        string copyErr;
        if (TryCopyShared(inputPath, tempWav, out copyErr))
        {
            effectiveInput = tempWav;
            copiedTemp = true;
        }
        else
        {
            Log("WARN: Could not create private .wav copy (" + copyErr + "), using direct input");
        }

        string tempOutBase = Path.Combine(Path.GetTempPath(), "cohere-out-" + Guid.NewGuid().ToString("N"));
        string tempSrt = tempOutBase + ".srt";
        string tempJson = tempOutBase + ".json";

        var crispArgs = new List<string>();
        crispArgs.Add("-m"); crispArgs.Add(modelPath);
        if (!string.Equals(backend, "auto", StringComparison.OrdinalIgnoreCase))
        {
            crispArgs.Add("--backend"); crispArgs.Add(backend);
        }
        crispArgs.Add("-f"); crispArgs.Add(effectiveInput);
        crispArgs.Add("-l"); crispArgs.Add(lang);
        crispArgs.Add("--transcript-mode"); crispArgs.Add(transcriptMode);

        if (!useGpu)
        {
            crispArgs.Add("--no-gpu");
        }
        if (!string.IsNullOrWhiteSpace(threads))
        {
            crispArgs.Add("-t"); crispArgs.Add(threads);
        }
        if (useVad)
        {
            crispArgs.Add("--vad");
            if (!string.IsNullOrWhiteSpace(vadModelPath)
                && (File.Exists(vadModelPath) || (vadModelPath.IndexOf('\\') < 0 && vadModelPath.IndexOf('/') < 0)))
            {
                crispArgs.Add("-vm"); crispArgs.Add(vadModelPath);
            }
        }
        List<string> parsedExtra = SplitCommandLineArgs(extraArgs);
        if (useWordSrt) parsedExtra = FilterWordSrtExtraArgs(parsedExtra);
        foreach (string ea in parsedExtra)
        {
            crispArgs.Add(ea);
        }
        if (useWordSrt) crispArgs.Add("-ojf");
        crispArgs.Add("-osrt");
        crispArgs.Add("-of"); crispArgs.Add(tempOutBase);

        string argString = string.Join(" ", crispArgs.ConvertAll(QuoteArg).ToArray());
        Log("Exec: " + crispExe + " " + argString);

        int exitCode = 1;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = crispExe,
                Arguments = argString,
                WorkingDirectory = Path.GetDirectoryName(crispExe),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.EnvironmentVariables["CRISPASR_GGUF_MMAP"] = "1";
            int parsedBatch;
            if (useGpu && int.TryParse(batchSize, out parsedBatch) && parsedBatch > 0)
            {
                psi.EnvironmentVariables["CRISPASR_COHERE_V2_BATCH"] = parsedBatch.ToString();
            }

            using (var proc = new Process { StartInfo = psi })
            {
                proc.OutputDataReceived += (s, e) => { if (e.Data != null) Console.WriteLine(e.Data); };
                proc.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    if (e.Data.IndexOf("VAD segment ", StringComparison.Ordinal) >= 0) return;
                    Console.Error.WriteLine(e.Data);
                };
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                proc.WaitForExit();
                exitCode = proc.ExitCode;
            }
        }
        catch (Exception ex)
        {
            Log("EXCEPTION: " + ex);
            Console.Error.WriteLine("cohere-shim exception: " + ex.Message);
            exitCode = 1;
        }
        finally
        {
            if (copiedTemp)
            {
                try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
            }
        }

        bool srtReady = false;
        int wordSrtCues = 0;
        string translateStatus = "off";
        try
        {
            List<SrtCue> cues = null;
            if (useWordSrt && File.Exists(tempJson) && new FileInfo(tempJson).Length > 0)
            {
                try
                {
                    cues = BuildCuesFromCrispJson(tempJson, maxLineChars, pauseSplitMs, maxCueMs);
                    if (cues != null) wordSrtCues = cues.Count;
                }
                catch (Exception ex)
                {
                    Log("WARN: BuildCuesFromCrispJson failed (" + ex.Message + "), falling back to CrispASR .srt");
                    cues = null;
                }
            }

            if ((cues == null || cues.Count == 0) && File.Exists(tempSrt) && new FileInfo(tempSrt).Length > 0)
            {
                cues = ParseSrtFile(tempSrt);
            }
            else if ((cues == null || cues.Count == 0) && File.Exists(outBase + ".srt") && new FileInfo(outBase + ".srt").Length > 0)
            {
                cues = ParseSrtFile(outBase + ".srt");
            }

            if (cues != null && cues.Count > 0)
            {
                translateStatus = TranslateCues(cues, cfg);
                string finalSrt = FormatSrt(cues);
                if (!string.IsNullOrEmpty(finalSrt))
                {
                    File.WriteAllText(targetSrt, finalSrt, new UTF8Encoding(true));
                    srtReady = true;
                }
            }

            if (!srtReady && File.Exists(tempSrt) && new FileInfo(tempSrt).Length > 0)
            {
                WriteUtf8WithBom(tempSrt, targetSrt);
                srtReady = true;
            }
            else if (!srtReady && File.Exists(outBase + ".srt") && new FileInfo(outBase + ".srt").Length > 0)
            {
                srtReady = true;
            }
        }
        finally
        {
            try { if (File.Exists(tempJson)) File.Delete(tempJson); } catch { }
            try { if (File.Exists(tempSrt)) File.Delete(tempSrt); } catch { }
        }

        swTotal.Stop();
        Log("=== Done: exitCode=" + exitCode + ", srtReady=" + srtReady + ", wordSrtCues=" + wordSrtCues + ", translate=" + translateStatus + ", targetSrt=" + targetSrt + ", elapsedMs=" + swTotal.ElapsedMilliseconds);
        return srtReady ? 0 : (exitCode != 0 ? exitCode : 1);
    }
}
