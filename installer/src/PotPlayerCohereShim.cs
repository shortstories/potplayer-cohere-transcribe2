using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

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
        string[] candidates = new[]
        {
            Path.Combine(LocalAppDataDir, "cohere-shim.ini"),
            Path.Combine(ProgramDataDir, "cohere-shim.ini"),
            Path.Combine(ExeDir, "cohere-shim.ini")
        };

        foreach (string path in candidates)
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

    static string BuildSrtFromCrispJson(string jsonPath, int maxLineChars, int pauseSplitMs, int maxCueMs, out int cueCount)
    {
        cueCount = 0;
        string jsonText = File.ReadAllText(jsonPath, Encoding.UTF8);
        var root = new CrispJsonParser(jsonText).Parse() as Dictionary<string, object>;
        var transcription = GetJsonArr(root, "transcription");
        if (transcription == null || transcription.Count == 0) return "";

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
                if (!string.IsNullOrWhiteSpace(segText))
                {
                    cues.Add(new SrtCue { Start = segFrom, End = segTo, Text = segText });
                }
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
                if (leftover.Length > 0)
                {
                    TimedToken lastTok = tokens[tokens.Count - 1];
                    lastTok.Text += leftover;
                    UpdatePunctFlags(lastTok);
                }
            }

            if (tokens.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(segText))
                {
                    cues.Add(new SrtCue { Start = segFrom, End = segTo, Text = segText });
                }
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
                        if (finished.Length > 0)
                        {
                            cues.Add(new SrtCue { Start = cueStart, End = Math.Max(cueStart, cueEnd), Text = finished });
                        }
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
                if (finished.Length > 0)
                {
                    cues.Add(new SrtCue { Start = cueStart, End = Math.Max(cueStart, cueEnd), Text = finished });
                }
            }
        }

        if (cues.Count == 0) return "";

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
        cueCount = cues.Count;
        return srt.ToString();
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
        string transcriptMode = GetCfg(cfg, "transcript_mode", "clean");
        bool useGpu = GetCfgBool(cfg, "use_gpu", false);
        string batchSize = GetCfg(cfg, "batch_size", useGpu ? "16" : "");
        string defaultThreads = Math.Min(16, Math.Max(4, Environment.ProcessorCount / 2)).ToString();
        string threads = GetCfg(cfg, "threads", defaultThreads);
        bool useVad = GetCfgBool(cfg, "use_vad", false);
        bool useWordSrt = GetCfgBool(cfg, "use_word_srt", true);
        int maxLineChars = GetCfgInt(cfg, "max_line_chars", 70, 16, 200);
        int pauseSplitMs = GetCfgInt(cfg, "pause_split_ms", 550, 150, 5000);
        int maxCueMs = GetCfgInt(cfg, "max_cue_ms", 6500, 1500, 30000);
        string extraArgs = GetCfg(cfg, "extra_args", "");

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
            if (File.Exists(vadModelPath))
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
                proc.ErrorDataReceived += (s, e) => { if (e.Data != null) Console.Error.WriteLine(e.Data); };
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
        try
        {
            if (useWordSrt && File.Exists(tempJson) && new FileInfo(tempJson).Length > 0)
            {
                try
                {
                    string builtSrt = BuildSrtFromCrispJson(tempJson, maxLineChars, pauseSplitMs, maxCueMs, out wordSrtCues);
                    if (!string.IsNullOrEmpty(builtSrt))
                    {
                        File.WriteAllText(targetSrt, builtSrt, new UTF8Encoding(true));
                        srtReady = true;
                    }
                }
                catch (Exception ex)
                {
                    Log("WARN: BuildSrtFromCrispJson failed (" + ex.Message + "), falling back to CrispASR .srt");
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
        Log("=== Done: exitCode=" + exitCode + ", srtReady=" + srtReady + ", wordSrtCues=" + wordSrtCues + ", targetSrt=" + targetSrt + ", elapsedMs=" + swTotal.ElapsedMilliseconds);
        return srtReady ? 0 : (exitCode != 0 ? exitCode : 1);
    }
}
