using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
    const string ShimMarkerNew = "POTPLAYER_COHERE_TRANSCRIBE2_SHIM_V1";
    const string ShimMarkerOld = "cohere-shim:";

    static readonly string ProgramDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "PotPlayerCohereTranscribe2");
    static readonly string ModelsDir = Path.Combine(ProgramDataDir, "models");
    static readonly string LogsDir = Path.Combine(ProgramDataDir, "logs");
    static readonly string LogFile = Path.Combine(LogsDir, "install.log");
    static readonly string IniPath = Path.Combine(ProgramDataDir, "cohere-shim.ini");
    static readonly string StatePath = Path.Combine(ProgramDataDir, "install-state.ini");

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
            if (len > 5 * 1024 * 1024) return false; // Genuine whisper-faster.exe is ~88 MB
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

    static string FindExistingLocalModel()
    {
        var candidates = new List<string>();
        candidates.Add(Path.Combine(ModelsDir, ModelFileName));

        string existingIniModel = ReadIniValue(IniPath, "model_path");
        if (!string.IsNullOrWhiteSpace(existingIniModel)) candidates.Add(existingIniModel);

        // Scan C:\Users\*\.gemini\antigravity\scratch\potplayer-cohere-transcribe2\models\...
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

    static bool DownloadWithCurl(string url, string partPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "curl.exe",
                Arguments = "-L -f -C - --retry 3 --retry-delay 3 -o \"" + partPath + "\" \"" + url + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var p = Process.Start(psi))
            {
                string err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode == 0 && File.Exists(partPath) && new FileInfo(partPath).Length == ExpectedModelSize)
                    return true;
                Log("curl.exe failed (exit=" + p.ExitCode + "): " + err);
            }
        }
        catch (Exception ex)
        {
            Log("curl.exe exception: " + ex.Message);
        }
        return false;
    }

    static bool DownloadWithDotNet(string url, string partPath)
    {
        try
        {
            ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls11 | SecurityProtocolType.Tls;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.UserAgent = "PotPlayerCohereTranscribe2Setup/1.0";
            req.AllowAutoRedirect = true;
            req.Timeout = 30000;
            req.ReadWriteTimeout = 60000;
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var stream = resp.GetResponseStream())
            using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                byte[] buf = new byte[1024 * 1024];
                int read;
                while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                {
                    fs.Write(buf, 0, read);
                }
            }
            return File.Exists(partPath) && new FileInfo(partPath).Length == ExpectedModelSize;
        }
        catch (Exception ex)
        {
            Log(".NET download exception: " + ex.Message);
            return false;
        }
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
        bool ok = DownloadWithCurl(ModelUrl, partPath);
        if (!ok)
        {
            Log("Retrying model download using .NET HttpWebRequest...");
            ok = DownloadWithDotNet(ModelUrl, partPath);
        }

        if (!ok)
        {
            Log("ERROR: Model download or size verification failed (expected " + ExpectedModelSize + " bytes).");
            return false;
        }

        if (File.Exists(targetModelPath)) File.Delete(targetModelPath);
        File.Move(partPath, targetModelPath);
        Log("Model ready at: " + targetModelPath);
        return true;
    }

    static int DoInstall(string installDir, string potOverride)
    {
        Directory.CreateDirectory(ProgramDataDir);
        Directory.CreateDirectory(ModelsDir);
        Directory.CreateDirectory(LogsDir);
        GrantUsersModifyOnDirectory(LogsDir);

        Log("=== SetupHelper install start: installDir=" + installDir + ", potOverride=" + potOverride);

        string potDir = FindPotPlayerDir(potOverride);
        if (string.IsNullOrEmpty(potDir))
        {
            Log("ERROR: Could not locate PotPlayer installation directory.");
            return 2;
        }
        Log("Detected PotPlayer directory: " + potDir);

        string targetModel = Path.Combine(ModelsDir, ModelFileName);
        if (!EnsureModelReady(targetModel))
        {
            return 4;
        }

        string slotDir = Path.Combine(potDir, @"Module\Whisper\Whisper-Faster");
        Directory.CreateDirectory(slotDir);
        string deployedExe = Path.Combine(slotDir, "whisper-faster.exe");
        string backupExe = Path.Combine(slotDir, "whisper-faster.exe.bak");
        string sourceShim = Path.Combine(installDir, @"shim\whisper-faster.exe");

        if (!File.Exists(sourceShim))
        {
            Log("ERROR: Source shim missing: " + sourceShim);
            return 3;
        }

        if (File.Exists(deployedExe))
        {
            if (IsOurShim(deployedExe))
            {
                Log("Existing whisper-faster.exe is already our shim; preserving backup if present.");
            }
            else if (!File.Exists(backupExe))
            {
                Log("Backing up original whisper-faster.exe -> " + backupExe);
                File.Copy(deployedExe, backupExe, false);
            }
        }

        File.Copy(sourceShim, deployedExe, true);
        Log("Deployed shim -> " + deployedExe);

        string crispExe = Path.Combine(installDir, @"crispasr\crispasr.exe");
        string vadModel = Path.Combine(installDir, @"models\ggml-silero-v6.3.0.bin");
        int threads = Math.Min(16, Math.Max(4, Environment.ProcessorCount / 2));

        // Preserve user settings if an existing ProgramData ini already exists; otherwise write clean defaults
        string transcriptMode = ReadIniValue(IniPath, "transcript_mode") ?? "clean";
        string useGpu = ReadIniValue(IniPath, "use_gpu") ?? "false";
        string iniThreads = ReadIniValue(IniPath, "threads") ?? threads.ToString();
        string useVad = ReadIniValue(IniPath, "use_vad") ?? "false";
        string extraArgs = ReadIniValue(IniPath, "extra_args") ?? "-sp -ml 70 --flush-after 1";
        string defLang = ReadIniValue(IniPath, "default_language") ?? "auto";
        string useFallback = ReadIniValue(IniPath, "use_fallback") ?? "false";

        var iniLines = new[]
        {
            "# Cohere Transcribe 2 (CrispASR) PotPlayer Shim Configuration",
            "crispasr_exe=" + crispExe,
            "model_path=" + targetModel,
            "vad_model_path=" + vadModel,
            "backend=auto",
            "transcript_mode=" + transcriptMode,
            "use_gpu=" + useGpu,
            "threads=" + iniThreads,
            "use_vad=" + useVad,
            "extra_args=" + extraArgs,
            "default_language=" + defLang,
            "fallback_exe=" + backupExe,
            "use_fallback=" + useFallback,
            "log_file=" + Path.Combine(LogsDir, "shim.log")
        };
        File.WriteAllLines(IniPath, iniLines, new UTF8Encoding(false));
        GrantUsersModifyOnFile(IniPath);
        Log("Wrote config: " + IniPath);

        var stateLines = new[]
        {
            "potplayer_dir=" + potDir,
            "deployed_exe=" + deployedExe,
            "backup_exe=" + backupExe
        };
        File.WriteAllLines(StatePath, stateLines, new UTF8Encoding(false));
        Log("=== SetupHelper install complete ===");
        return 0;
    }

    static int DoUninstall(string installDir)
    {
        Log("=== SetupHelper uninstall start: installDir=" + installDir);

        string deployedExe = ReadIniValue(StatePath, "deployed_exe");
        string backupExe = ReadIniValue(StatePath, "backup_exe");
        if (string.IsNullOrWhiteSpace(deployedExe))
        {
            string potDir = FindPotPlayerDir("");
            if (!string.IsNullOrEmpty(potDir))
            {
                string slotDir = Path.Combine(potDir, @"Module\Whisper\Whisper-Faster");
                deployedExe = Path.Combine(slotDir, "whisper-faster.exe");
                backupExe = Path.Combine(slotDir, "whisper-faster.exe.bak");
            }
        }

        if (!string.IsNullOrWhiteSpace(deployedExe) && File.Exists(deployedExe))
        {
            if (IsOurShim(deployedExe))
            {
                if (!string.IsNullOrWhiteSpace(backupExe) && File.Exists(backupExe))
                {
                    Log("Restoring backup: " + backupExe + " -> " + deployedExe);
                    File.Copy(backupExe, deployedExe, true);
                    File.Delete(backupExe);
                }
                else
                {
                    Log("Removing deployed shim (no backup present): " + deployedExe);
                    File.Delete(deployedExe);
                }
            }
            else
            {
                Log("deployed_exe is not our shim, leaving untouched: " + deployedExe);
            }
        }

        try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { }
        Log("Preserved model cache in: " + ModelsDir);
        Log("=== SetupHelper uninstall complete ===");
        return 0;
    }

    static int Main(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: SetupHelper.exe <install|uninstall> <InstallDir> [PotPlayerDir]");
            return 1;
        }

        string mode = args[0].Trim().ToLowerInvariant();
        string installDir = CleanDirArg(args[1]);
        string potOverride = args.Length >= 3 ? args[2] : "";

        try
        {
            if (mode == "install") return DoInstall(installDir, potOverride);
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
