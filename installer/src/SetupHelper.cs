using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

static class SetupHelper
{
    const string ModelFileName = "cohere-transcribe-2-q8_0.gguf";
    const long ExpectedModelSize = 2313732064L;
    const string ModelUrl = "https://huggingface.co/cstr/cohere-transcribe-2.0-GGUF/resolve/main/cohere-transcribe-2-q8_0.gguf";
    const string CrispTag = "v0.8.57";
    const string ShimMarkerNew = "POTPLAYER_COHERE_TRANSCRIBE2_SHIM_V1";
    const string ShimMarkerOld = "cohere-shim:";

    static readonly string ProgramDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "PotPlayerCohereTranscribe2");
    static readonly string ModelsDir = Path.Combine(ProgramDataDir, "models");
    static readonly string CrispRootDir = Path.Combine(ProgramDataDir, "crispasr");
    static readonly string LogsDir = Path.Combine(ProgramDataDir, "logs");
    static readonly string LogFile = Path.Combine(LogsDir, "install.log");
    static readonly string IniPath = Path.Combine(ProgramDataDir, "cohere-shim.ini");
    static readonly string StatePath = Path.Combine(ProgramDataDir, "install-state.ini");

    struct GpuProfile
    {
        public string Build;       // cuda13 | cuda | cpu
        public bool UseGpu;
        public int BatchSize;
        public double ComputeCap;
        public int VramMiB;
    }

    static void Log(string msg)
    {
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + msg;
        Console.WriteLine(line);
        try
        {
            if (!Directory.Exists(LogsDir)) Directory.CreateDirectory(LogsDir);
            File.AppendAllText(LogFile, line + Environment.NewLine, new UTF8Encoding(true));
        }
        catch { }
    }

    static string CleanDirArg(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Trim().Trim('"').Trim();
        if (s.EndsWith("\\.")) s = s.Substring(0, s.Length - 1);
        return Path.GetFullPath(s).TrimEnd('\\', '/');
    }

    static void QueryNvidiaSmi(out double maxCap, out int maxVramMiB)
    {
        maxCap = 0.0;
        maxVramMiB = 0;

        string[] smiCandidates = new[]
        {
            "nvidia-smi.exe",
            Path.Combine(Environment.SystemDirectory, "nvidia-smi.exe"),
            @"C:\Program Files\NVIDIA Corporation\NVSMI\nvidia-smi.exe"
        };

        string smiPath = null;
        foreach (string c in smiCandidates)
        {
            if (c == "nvidia-smi.exe" || File.Exists(c)) { smiPath = c; break; }
        }
        if (smiPath == null) return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = smiPath,
                Arguments = "--query-gpu=compute_cap,memory.total --format=csv,noheader,nounits",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                string output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(8000);
                if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(output)) return;

                foreach (string rawLine in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] parts = rawLine.Split(',');
                    if (parts.Length < 2) continue;
                    double cap;
                    int vram;
                    if (double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out cap))
                    {
                        if (cap > maxCap) maxCap = cap;
                    }
                    if (int.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out vram))
                    {
                        if (vram > maxVramMiB) maxVramMiB = vram;
                    }
                }
            }
        }
        catch { }
    }

    static GpuProfile DetectGpuProfile(string buildOverride)
    {
        double maxCap;
        int maxVram;
        QueryNvidiaSmi(out maxCap, out maxVram);

        string ov = (buildOverride ?? "").Trim().ToLowerInvariant();
        string build;
        bool useGpu;

        if (ov == "cuda13" || ov == "cuda" || ov == "cpu")
        {
            build = ov;
            useGpu = (ov != "cpu");
        }
        else
        {
            if (maxCap >= 10.0)
            {
                build = "cuda13";
                useGpu = true;
            }
            else if (maxCap >= 7.5)
            {
                build = "cuda";
                useGpu = true;
            }
            else
            {
                build = "cpu";
                useGpu = false;
            }
        }

        int batchSize = 8;
        if (useGpu)
        {
            if (maxVram >= 20000) batchSize = 32;
            else if (maxVram >= 10000) batchSize = 16;
            else batchSize = 8;
        }

        return new GpuProfile
        {
            Build = build,
            UseGpu = useGpu,
            BatchSize = batchSize,
            ComputeCap = maxCap,
            VramMiB = maxVram
        };
    }

    static bool IsPotPlayerDir(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return false;
        return File.Exists(Path.Combine(dir, "PotPlayerMini64.exe"))
            || File.Exists(Path.Combine(dir, "PotPlayer64.exe"))
            || File.Exists(Path.Combine(dir, "PotPlayerMini.exe"))
            || File.Exists(Path.Combine(dir, "PotPlayer.exe"));
    }

    static string DetectPotPlayerFromUninstallKey(RegistryHive hive, RegistryView view)
    {
        try
        {
            using (var baseKey = RegistryKey.OpenBaseKey(hive, view))
            using (var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
            {
                if (uninstall == null) return null;
                foreach (string subName in uninstall.GetSubKeyNames())
                {
                    using (var sub = uninstall.OpenSubKey(subName))
                    {
                        if (sub == null) continue;
                        string dn = sub.GetValue("DisplayName") as string;
                        if (string.IsNullOrEmpty(dn) || dn.IndexOf("PotPlayer", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        string loc = sub.GetValue("InstallLocation") as string;
                        if (!string.IsNullOrWhiteSpace(loc))
                        {
                            loc = loc.Trim().Trim('"').TrimEnd('\\', '/');
                            if (IsPotPlayerDir(loc)) return loc;
                        }

                        string icon = sub.GetValue("DisplayIcon") as string;
                        if (!string.IsNullOrWhiteSpace(icon))
                        {
                            int comma = icon.IndexOf(',');
                            if (comma > 0) icon = icon.Substring(0, comma);
                            icon = icon.Trim().Trim('"');
                            string iconDir = Path.GetDirectoryName(icon);
                            if (IsPotPlayerDir(iconDir)) return iconDir;
                        }
                    }
                }
            }
        }
        catch { }
        return null;
    }

    static string FindPotPlayerDir(string overrideDir)
    {
        if (!string.IsNullOrWhiteSpace(overrideDir))
        {
            string clean = CleanDirArg(overrideDir);
            if (IsPotPlayerDir(clean)) return clean;
            Log("WARN: POTPLAYERDIR override is not a valid PotPlayer directory: " + clean);
        }

        string[] regResults = new[]
        {
            DetectPotPlayerFromUninstallKey(RegistryHive.LocalMachine, RegistryView.Registry64),
            DetectPotPlayerFromUninstallKey(RegistryHive.LocalMachine, RegistryView.Registry32),
            DetectPotPlayerFromUninstallKey(RegistryHive.CurrentUser, RegistryView.Default)
        };
        foreach (string r in regResults)
        {
            if (IsPotPlayerDir(r)) return r;
        }

        string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] candidates = new[]
        {
            Path.Combine(pf64, @"DAUM\PotPlayer"),
            Path.Combine(pf86, @"DAUM\PotPlayer"),
            Path.Combine(local, @"Programs\PotPlayer"),
            @"C:\Program Files\DAUM\PotPlayer",
            @"C:\Program Files (x86)\DAUM\PotPlayer"
        };
        foreach (string c in candidates)
        {
            if (IsPotPlayerDir(c)) return c;
        }
        return null;
    }

    static void GrantUsersModifyOnDirectory(string dirPath)
    {
        try
        {
            if (!Directory.Exists(dirPath)) Directory.CreateDirectory(dirPath);
            var sid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var ds = Directory.GetAccessControl(dirPath);
            ds.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            Directory.SetAccessControl(dirPath, ds);
        }
        catch (Exception ex)
        {
            Log("WARN: Failed to set ACL on dir " + dirPath + ": " + ex.Message);
        }
    }

    static void GrantUsersModifyOnFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return;
            var sid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var fs = File.GetAccessControl(filePath);
            fs.AddAccessRule(new FileSystemAccessRule(
                sid,
                FileSystemRights.Modify,
                AccessControlType.Allow));
            File.SetAccessControl(filePath, fs);
        }
        catch (Exception ex)
        {
            Log("WARN: Failed to set ACL on file " + filePath + ": " + ex.Message);
        }
    }

    static bool ContainsUtf16Marker(byte[] haystack, string marker)
    {
        byte[] needle = Encoding.Unicode.GetBytes(marker);
        if (needle.Length == 0 || haystack.Length < needle.Length) return false;
        int limit = haystack.Length - needle.Length;
        for (int i = 0; i <= limit; i++)
        {
            bool match = true;
            for (int j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j]) { match = false; break; }
            }
            if (match) return true;
        }
        return false;
    }

    static bool IsOurShim(string exePath)
    {
        if (!File.Exists(exePath)) return false;
        try
        {
            long len = new FileInfo(exePath).Length;
            if (len > 5 * 1024 * 1024) return false;
            byte[] data = File.ReadAllBytes(exePath);
            return ContainsUtf16Marker(data, ShimMarkerNew) || ContainsUtf16Marker(data, ShimMarkerOld);
        }
        catch
        {
            return false;
        }
    }

    static string ReadIniValue(string path, string key)
    {
        if (!File.Exists(path)) return null;
        try
        {
            foreach (string rawLine in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                int eq = line.IndexOf('=');
                if (eq > 0 && line.Substring(0, eq).Trim().Equals(key, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(eq + 1).Trim();
            }
        }
        catch { }
        return null;
    }

    static void CopyDirectoryRecursive(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.GetFiles(srcDir))
        {
            File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), true);
        }
        foreach (string sub in Directory.GetDirectories(srcDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
        }
    }

    static bool DownloadFile(string url, string dstPath, long expectedMinBytes)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "curl.exe",
                Arguments = "-L -f -C - --retry 3 --retry-delay 3 -o \"" + dstPath + "\" \"" + url + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                string err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode == 0 && File.Exists(dstPath) && new FileInfo(dstPath).Length >= expectedMinBytes)
                    return true;
                Log("curl.exe failed (exit=" + p.ExitCode + "): " + err);
            }
        }
        catch (Exception ex)
        {
            Log("curl.exe exception: " + ex.Message);
        }

        try
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "PotPlayerCohereTranscribe2Setup/1.1";
            req.AllowAutoRedirect = true;
            req.Timeout = 30000;
            req.ReadWriteTimeout = 60000;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var stream = resp.GetResponseStream())
            using (var fs = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buf = new byte[1024 * 1024];
                int read;
                while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                {
                    fs.Write(buf, 0, read);
                }
            }
            return File.Exists(dstPath) && new FileInfo(dstPath).Length >= expectedMinBytes;
        }
        catch (Exception ex)
        {
            Log(".NET download exception: " + ex.Message);
            return false;
        }
    }

    static string EnsureCrispAsrReady(string build)
    {
        string targetDir = Path.Combine(CrispRootDir, build);
        string targetExe = Path.Combine(targetDir, "crispasr.exe");
        if (File.Exists(targetExe))
        {
            Log("CrispASR (" + build + ") already present: " + targetExe);
            return targetExe;
        }

        // Reuse existing local scratch CrispASR runtime if available
        try
        {
            string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Users");
            if (Directory.Exists(usersRoot))
            {
                foreach (string userDir in Directory.GetDirectories(usersRoot))
                {
                    string candDir = Path.Combine(userDir, @".gemini\antigravity\scratch\potplayer-cohere-transcribe2\crispasr\crispasr-windows-x86_64-" + build);
                    if (File.Exists(Path.Combine(candDir, "crispasr.exe")))
                    {
                        Log("Reusing existing local CrispASR (" + build + "): " + candDir + " -> " + targetDir);
                        CopyDirectoryRecursive(candDir, targetDir);
                        if (File.Exists(targetExe)) return targetExe;
                    }
                }
            }
        }
        catch { }

        string assetName = "crispasr-windows-x86_64-" + build + ".zip";
        string url = "https://github.com/CrispStrobe/CrispASR/releases/download/" + CrispTag + "/" + assetName;
        string zipPart = Path.Combine(CrispRootDir, assetName + ".part");
        string tmpExtract = Path.Combine(CrispRootDir, "_extract_" + build);
        Directory.CreateDirectory(CrispRootDir);

        Log("Downloading CrispASR " + CrispTag + " (" + build + ") from " + url);
        if (!DownloadFile(url, zipPart, 1024 * 1024))
        {
            Log("ERROR: Failed to download " + assetName);
            return null;
        }

        try
        {
            if (Directory.Exists(tmpExtract)) Directory.Delete(tmpExtract, true);
            ZipFile.ExtractToDirectory(zipPart, tmpExtract);

            string sourceDir = tmpExtract;
            if (!File.Exists(Path.Combine(sourceDir, "crispasr.exe")))
            {
                foreach (string sub in Directory.GetDirectories(tmpExtract))
                {
                    if (File.Exists(Path.Combine(sub, "crispasr.exe")))
                    {
                        sourceDir = sub;
                        break;
                    }
                }
            }

            if (!File.Exists(Path.Combine(sourceDir, "crispasr.exe")))
            {
                Log("ERROR: crispasr.exe missing after extracting " + assetName);
                return null;
            }

            if (Directory.Exists(targetDir)) Directory.Delete(targetDir, true);
            CopyDirectoryRecursive(sourceDir, targetDir);
            Log("CrispASR (" + build + ") ready at: " + targetExe);
            return targetExe;
        }
        catch (Exception ex)
        {
            Log("ERROR extracting CrispASR zip: " + ex.Message);
            return null;
        }
        finally
        {
            try { if (File.Exists(zipPart)) File.Delete(zipPart); } catch { }
            try { if (Directory.Exists(tmpExtract)) Directory.Delete(tmpExtract, true); } catch { }
        }
    }

    static string FindExistingLocalModel()
    {
        var candidates = new List<string>();
        candidates.Add(Path.Combine(ModelsDir, ModelFileName));

        string existingIniModel = ReadIniValue(IniPath, "model_path");
        if (!string.IsNullOrWhiteSpace(existingIniModel)) candidates.Add(existingIniModel);

        try
        {
            string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Users");
            if (Directory.Exists(usersRoot))
            {
                foreach (string userDir in Directory.GetDirectories(usersRoot))
                {
                    candidates.Add(Path.Combine(userDir, @".gemini\antigravity\scratch\potplayer-cohere-transcribe2\models\" + ModelFileName));
                }
            }
        }
        catch { }

        foreach (string c in candidates)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(c) && File.Exists(c) && new FileInfo(c).Length == ExpectedModelSize)
                    return c;
            }
            catch { }
        }
        return null;
    }

    static bool EnsureModelReady(string targetModelPath)
    {
        if (File.Exists(targetModelPath) && new FileInfo(targetModelPath).Length == ExpectedModelSize)
        {
            Log("Model already present at target: " + targetModelPath);
            return true;
        }

        string existing = FindExistingLocalModel();
        if (existing != null && !existing.Equals(targetModelPath, StringComparison.OrdinalIgnoreCase))
        {
            Log("Reusing existing local model: " + existing + " -> " + targetModelPath);
            string tmpCopy = targetModelPath + ".part";
            File.Copy(existing, tmpCopy, true);
            if (File.Exists(targetModelPath)) File.Delete(targetModelPath);
            File.Move(tmpCopy, targetModelPath);
            return new FileInfo(targetModelPath).Length == ExpectedModelSize;
        }

        string partPath = targetModelPath + ".part";
        Log("Downloading Cohere Transcribe 2 (2B Q8_0, ~2.15 GiB) from " + ModelUrl);
        if (!DownloadFile(ModelUrl, partPath, ExpectedModelSize))
        {
            Log("ERROR: Model download or size verification failed (expected " + ExpectedModelSize + " bytes).");
            return false;
        }

        if (new FileInfo(partPath).Length != ExpectedModelSize)
        {
            Log("ERROR: Downloaded model size mismatch.");
            return false;
        }

        if (File.Exists(targetModelPath)) File.Delete(targetModelPath);
        File.Move(partPath, targetModelPath);
        Log("Model ready at: " + targetModelPath);
        return true;
    }

    static void DeployShimToDir(string sourceShim, string slotDir, List<string> deployedList)
    {
        try
        {
            Directory.CreateDirectory(slotDir);
            string deployedExe = Path.Combine(slotDir, "whisper-faster.exe");
            string backupExe = Path.Combine(slotDir, "whisper-faster.exe.bak");

            if (File.Exists(deployedExe))
            {
                if (IsOurShim(deployedExe))
                {
                    Log("Existing whisper-faster.exe is already our shim; preserving backup if present: " + deployedExe);
                }
                else if (!File.Exists(backupExe))
                {
                    Log("Backing up original whisper-faster.exe -> " + backupExe);
                    File.Copy(deployedExe, backupExe, false);
                }
            }

            File.Copy(sourceShim, deployedExe, true);
            Log("Deployed shim -> " + deployedExe);
            if (!deployedList.Contains(deployedExe)) deployedList.Add(deployedExe);
        }
        catch (Exception ex)
        {
            Log("WARN: Could not deploy shim to " + slotDir + ": " + ex.Message);
        }
    }

    static int DoInstall(string installDir, string potOverride, string buildOverride)
    {
        Directory.CreateDirectory(ProgramDataDir);
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(CrispRootDir);
        Directory.CreateDirectory(LogsDir);
        GrantUsersModifyOnDirectory(LogsDir);

        Log("=== SetupHelper v1.1.0 install start: installDir=" + installDir + ", potOverride=" + potOverride + ", buildOverride=" + buildOverride);

        string potDir = FindPotPlayerDir(potOverride);
        if (string.IsNullOrEmpty(potDir))
        {
            Log("ERROR: Could not locate PotPlayer installation directory.");
            return 2;
        }
        Log("Detected PotPlayer directory: " + potDir);

        GpuProfile gpu = DetectGpuProfile(buildOverride);
        Log(string.Format(CultureInfo.InvariantCulture,
            "GPU profile: compute_cap={0:F1}, vram_mib={1}, build={2}, use_gpu={3}, batch_size={4}",
            gpu.ComputeCap, gpu.VramMiB, gpu.Build, gpu.UseGpu, gpu.BatchSize));

        string crispExe = EnsureCrispAsrReady(gpu.Build);
        if (string.IsNullOrEmpty(crispExe))
        {
            return 5;
        }

        string targetModel = Path.Combine(ModelsDir, ModelFileName);
        if (!EnsureModelReady(targetModel))
        {
            return 4;
        }

        string sourceShim = Path.Combine(installDir, @"shim\whisper-faster.exe");
        if (!File.Exists(sourceShim))
        {
            Log("ERROR: Source shim missing: " + sourceShim);
            return 3;
        }

        string moduleSlotDir = Path.Combine(potDir, @"Module\Whisper\Whisper-Faster");
        string primaryBackup = Path.Combine(moduleSlotDir, "whisper-faster.exe.bak");
        var deployedExes = new List<string>();

        DeployShimToDir(sourceShim, moduleSlotDir, deployedExes);
        DeployShimToDir(sourceShim, Path.Combine(potDir, @"Engine\Whisper-Faster"), deployedExes);

        try
        {
            string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Users");
            if (Directory.Exists(usersRoot))
            {
                foreach (string userDir in Directory.GetDirectories(usersRoot))
                {
                    string roaming = Path.Combine(userDir, @"AppData\Roaming");
                    if (Directory.Exists(Path.Combine(roaming, "PotPlayer64")))
                    {
                        DeployShimToDir(sourceShim, Path.Combine(roaming, @"PotPlayer64\Engine\Whisper-Faster"), deployedExes);
                    }
                    if (Directory.Exists(Path.Combine(roaming, "PotPlayerMini64")))
                    {
                        DeployShimToDir(sourceShim, Path.Combine(roaming, @"PotPlayerMini64\Engine\Whisper-Faster"), deployedExes);
                    }
                }
            }
        }
        catch { }

        string sourceTranslateAs = Path.Combine(installDir, @"extension\SubtitleTranslate - OpenAI Compatible.as");
        string deployedTranslateAs = "";
        if (File.Exists(sourceTranslateAs))
        {
            string translateDir = Path.Combine(potDir, @"Extension\Subtitle\Translate");
            Directory.CreateDirectory(translateDir);
            deployedTranslateAs = Path.Combine(translateDir, "SubtitleTranslate - OpenAI Compatible.as");
            File.Copy(sourceTranslateAs, deployedTranslateAs, true);
            Log("Deployed translation extension -> " + deployedTranslateAs);
        }

        string vadModel = Path.Combine(installDir, @"models\ggml-silero-v6.3.0.bin");
        int threads = Math.Min(16, Math.Max(4, Environment.ProcessorCount / 2));

        string transcriptMode = ReadIniValue(IniPath, "transcript_mode") ?? "verbatim";
        string iniThreads = ReadIniValue(IniPath, "threads") ?? threads.ToString();
        string useVad = ReadIniValue(IniPath, "use_vad") ?? "true";
        string useWordSrt = ReadIniValue(IniPath, "use_word_srt") ?? "true";
        string extraArgs = ReadIniValue(IniPath, "extra_args") ?? "-vp 150 -vsd 1500 -vmsd 15 --frequency-penalty 0.2";
        string defLang = ReadIniValue(IniPath, "default_language") ?? "auto";
        string useFallback = ReadIniValue(IniPath, "use_fallback") ?? "false";
        string trMode = ReadIniValue(IniPath, "translate_mode") ?? "off";
        string trTarget = ReadIniValue(IniPath, "translate_target") ?? "ko";
        string trLayout = ReadIniValue(IniPath, "translate_layout") ?? "translated";
        string trApiUrl = ReadIniValue(IniPath, "translate_api_url") ?? "";
        string trApiModel = ReadIniValue(IniPath, "translate_api_model") ?? "";
        string trApiKey = ReadIniValue(IniPath, "translate_api_key") ?? "";
        string trDisableThink = ReadIniValue(IniPath, "translate_disable_thinking") ?? "true";
        string trLlamaExe = ReadIniValue(IniPath, "translate_llama_exe") ?? Path.Combine(ProgramDataDir, @"llama\llama-completion.exe");
        string trLocalModel = ReadIniValue(IniPath, "translate_local_model") ?? Path.Combine(ProgramDataDir, @"models\plamo-3-translate-2b-Q4_K_M.gguf");
        string trBatch = ReadIniValue(IniPath, "translate_batch_size") ?? "30";
        string trLocalBatch = ReadIniValue(IniPath, "translate_local_batch_size") ?? "80";
        string trConc = ReadIniValue(IniPath, "translate_concurrency") ?? "4";
        string trLocalConc = ReadIniValue(IniPath, "translate_local_concurrency") ?? "3";

        var iniLines = new[]
        {
            "# Cohere Transcribe 2 (CrispASR) PotPlayer Shim Configuration",
            "crispasr_exe=" + crispExe,
            "model_path=" + targetModel,
            "vad_model_path=" + vadModel,
            "backend=auto",
            "transcript_mode=" + transcriptMode,
            "use_gpu=" + (gpu.UseGpu ? "true" : "false"),
            "batch_size=" + gpu.BatchSize.ToString(),
            "threads=" + iniThreads,
            "use_vad=" + useVad,
            "use_word_srt=" + useWordSrt,
            "extra_args=" + extraArgs,
            "default_language=" + defLang,
            "fallback_exe=" + primaryBackup,
            "use_fallback=" + useFallback,
            "log_file=" + Path.Combine(LogsDir, "shim.log"),
            "",
            "# One-shot subtitle translation: off | hybrid (LAN -> PLaMo-3 CLI) | lan | local",
            "translate_mode=" + trMode,
            "translate_target=" + trTarget,
            "translate_layout=" + trLayout,
            "translate_api_url=" + trApiUrl,
            "translate_api_model=" + trApiModel,
            "translate_api_key=" + trApiKey,
            "translate_disable_thinking=" + trDisableThink,
            "translate_llama_exe=" + trLlamaExe,
            "translate_local_model=" + trLocalModel,
            "translate_batch_size=" + trBatch,
            "translate_local_batch_size=" + trLocalBatch,
            "translate_concurrency=" + trConc,
            "translate_local_concurrency=" + trLocalConc
        };
        File.WriteAllLines(IniPath, iniLines, new UTF8Encoding(false));
        GrantUsersModifyOnFile(IniPath);
        Log("Wrote config: " + IniPath);

        var stateLines = new[]
        {
            "potplayer_dir=" + potDir,
            "deployed_exe=" + Path.Combine(moduleSlotDir, "whisper-faster.exe"),
            "deployed_exes=" + string.Join("|", deployedExes.ToArray()),
            "backup_exe=" + primaryBackup,
            "deployed_translate_as=" + deployedTranslateAs
        };
        File.WriteAllLines(StatePath, stateLines, new UTF8Encoding(false));
        Log("=== SetupHelper v1.1.0 install complete ===");
        return 0;
    }

    static int DoUninstall(string installDir)
    {
        Log("=== SetupHelper uninstall start: installDir=" + installDir);

        string deployedExesRaw = ReadIniValue(StatePath, "deployed_exes");
        string deployedExe = ReadIniValue(StatePath, "deployed_exe");
        var targets = new List<string>();
        if (!string.IsNullOrWhiteSpace(deployedExesRaw))
        {
            foreach (string part in deployedExesRaw.Split('|'))
            {
                if (!string.IsNullOrWhiteSpace(part) && !targets.Contains(part)) targets.Add(part);
            }
        }
        if (!string.IsNullOrWhiteSpace(deployedExe) && !targets.Contains(deployedExe)) targets.Add(deployedExe);

        if (targets.Count == 0)
        {
            string potDir = FindPotPlayerDir("");
            if (!string.IsNullOrEmpty(potDir))
            {
                targets.Add(Path.Combine(potDir, @"Module\Whisper\Whisper-Faster\whisper-faster.exe"));
                targets.Add(Path.Combine(potDir, @"Engine\Whisper-Faster\whisper-faster.exe"));
            }
        }

        foreach (string exeTarget in targets)
        {
            if (string.IsNullOrWhiteSpace(exeTarget) || !File.Exists(exeTarget)) continue;
            string bak = exeTarget + ".bak";
            if (IsOurShim(exeTarget))
            {
                if (File.Exists(bak))
                {
                    Log("Restoring backup: " + bak + " -> " + exeTarget);
                    File.Copy(bak, exeTarget, true);
                    File.Delete(bak);
                }
                else
                {
                    Log("Removing deployed shim (no backup present): " + exeTarget);
                    File.Delete(exeTarget);
                }
            }
            else
            {
                Log("Target is not our shim, leaving untouched: " + exeTarget);
            }
        }

        string deployedTranslateAs = ReadIniValue(StatePath, "deployed_translate_as");
        if (!string.IsNullOrWhiteSpace(deployedTranslateAs) && File.Exists(deployedTranslateAs))
        {
            try
            {
                File.Delete(deployedTranslateAs);
                Log("Removed translation extension: " + deployedTranslateAs);
            }
            catch (Exception ex)
            {
                Log("WARN: Failed to remove translation extension: " + ex.Message);
            }
        }

        try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { }
        Log("Preserved model/runtime cache in: " + ProgramDataDir);
        Log("=== SetupHelper uninstall complete ===");
        return 0;
    }

    static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: SetupHelper.exe <install|uninstall|detect> ...");
            return 1;
        }

        string mode = args[0].Trim().ToLowerInvariant();

        try
        {
            if (mode == "detect")
            {
                string ov = args.Length >= 2 ? args[1] : "";
                GpuProfile gp = DetectGpuProfile(ov);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "build={0} use_gpu={1} batch_size={2} compute_cap={3:F1} vram_mib={4}",
                    gp.Build, gp.UseGpu ? "true" : "false", gp.BatchSize, gp.ComputeCap, gp.VramMiB));
                return 0;
            }

            if (args.Length < 2)
            {
                Console.Error.WriteLine("Usage: SetupHelper.exe <install|uninstall> <InstallDir> [PotPlayerDir] [CrispAsrBuild]");
                return 1;
            }

            string installDir = CleanDirArg(args[1]);
            string potOverride = args.Length >= 3 ? args[2] : "";
            string buildOverride = args.Length >= 4 ? args[3] : "auto";

            if (mode == "install") return DoInstall(installDir, potOverride, buildOverride);
            if (mode == "uninstall") return DoUninstall(installDir);
            Console.Error.WriteLine("Unknown mode: " + mode);
            return 1;
        }
        catch (Exception ex)
        {
            Log("FATAL: " + ex);
            return 1;
        }
    }
}
