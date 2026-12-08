using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        string extraArgs = GetCfg(cfg, "extra_args", "-sp -ml 70 --flush-after 1");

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
        foreach (string ea in SplitCommandLineArgs(extraArgs))
        {
            crispArgs.Add(ea);
        }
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
        if (File.Exists(tempSrt) && new FileInfo(tempSrt).Length > 0)
        {
            WriteUtf8WithBom(tempSrt, targetSrt);
            srtReady = true;
            try { File.Delete(tempSrt); } catch { }
        }
        else if (File.Exists(outBase + ".srt") && new FileInfo(outBase + ".srt").Length > 0)
        {
            srtReady = true;
        }

        swTotal.Stop();
        Log("=== Done: exitCode=" + exitCode + ", srtReady=" + srtReady + ", targetSrt=" + targetSrt + ", elapsedMs=" + swTotal.ElapsedMilliseconds);
        return srtReady ? 0 : (exitCode != 0 ? exitCode : 1);
    }
}
