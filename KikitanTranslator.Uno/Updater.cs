// FORK (feed-overlay): simple self-updater for the portable distribution.
// Compares a version.txt on the feed-overlay-latest release against the local
// one; on mismatch downloads KikuVRCTan-portable.zip, then applies it with a
// batch script that copies the new files over after this process exits
// (config.json is preserved). The user clicks "Restart to update" when ready.
// FORK (linux): same flow against the linux-latest release tarball, applied
// with a shell script. Separate release because the linux branch is
// permanent and its build numbers diverge from feed-overlay's.

using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Linq;
using KikitanTranslator.Utility;
using Serilog;

namespace KikitanTranslator.Uno;

public sealed class Updater
{
    // Linux tracks its own release; dev channel is Windows-only.
    private static string ReleaseBase => OperatingSystem.IsWindows()
        ? "https://github.com/MLG-SERBUR/KikuVRCTan/releases/download/"
          + (AppConfig.ConfigObject.UseDevBuilds ? "dev" : "feed-overlay-latest")
        : "https://github.com/MLG-SERBUR/KikuVRCTan/releases/download/linux-latest";

    // channel.txt ships in the zip ("master"/"dev"); dev builds
    // auto-start, auto-restart on update, and seed the overlay.
    internal static bool IsDevBuild =>
        File.Exists(Path.Combine(AppContext.BaseDirectory, "channel.txt"))
        && File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "channel.txt")).Trim() == "dev";
    private static bool ChannelSwitch =>
        OperatingSystem.IsWindows() && IsDevBuild != AppConfig.ConfigObject.UseDevBuilds;
    private static string ZipName => OperatingSystem.IsWindows()
        ? "KikuVRCTan-portable.zip"
        : "KikuVRCTan-linux-x64.tar.gz";
    // FORK (linux): no small update tarball is published; naming the
    // full tarball here makes the runtime-stamp shortcut a no-op.
    private static string UpdateZipName => OperatingSystem.IsWindows()
        ? "KikuVRCTan-update.zip"
        : "KikuVRCTan-linux-x64.tar.gz";
    private static string AppExe => OperatingSystem.IsWindows() ? "KikuVRCTan.exe" : "KikuVRCTan";

    public event Action<string>? StatusChanged;
    public event Action? UpdateReady;
    // FORK: Notify mode — a newer version exists but was not downloaded.
    public event Action? UpdateAvailable;

    private string? _downloadedZip;
    private string? _downloadedVersion;

    // FORK: the pending download lives in temp; a sidecar version file
    // beside it lets a restarted process know which version is already
    // downloaded, so the startup check can compare against the remote
    // instead of blindly re-downloading or blindly trusting the zip.
    private static string ZipPath => Path.Combine(Path.GetTempPath(), ZipName);
    private static string PendingVersionPath =>
        Path.Combine(Path.GetTempPath(), ZipName + ".version.txt");

    // FORK: result of a check — the startup check stays silent when up
    // to date, but a manual check (button) wants an answer.
    public enum UpdateCheckResult { UpToDate, UpdateReady, UpdateAvailable, Failed }

    // FORK: one check at a time — a manual click during the startup
    // check (or a double click) joins the in-flight one instead of
    // downloading the same zip twice to the same temp path. The lock
    // makes the check-and-set atomic: without it the startup check
    // (thread-pool) and a button click (UI thread) could both pass
    // the in-flight test and start two downloads.
    private readonly object _checkLock = new();
    private Task<UpdateCheckResult>? _inFlight;

    public Task<UpdateCheckResult> CheckAsync(bool download = true)
    {
        lock (_checkLock)
        {
            // FORK: a pending download does not skip the check — the
            // remote version is always fetched and compared against
            // both the local version and the downloaded one, so a
            // newer release replaces the pending zip instead of the
            // restart applying a stale build. The zip is only
            // re-downloaded when the remote actually moved.
            if (_inFlight is { IsCompleted: false })
                return _inFlight;
            _inFlight = CheckAsyncCore(download);
            return _inFlight;
        }
    }

    private void LoadPending()
    {
        if (_downloadedZip != null) return;
        if (File.Exists(ZipPath) && File.Exists(PendingVersionPath))
        {
            _downloadedZip = ZipPath;
            _downloadedVersion = File.ReadAllText(PendingVersionPath).Trim();
        }
    }

    private void ClearPending()
    {
        _downloadedZip = null;
        _downloadedVersion = null;
        try { File.Delete(PendingVersionPath); } catch { /* best effort */ }
    }

    private async Task<UpdateCheckResult> CheckAsyncCore(bool download)
    {
        try
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("KikuVRCTan-updater");

            LoadPending();
            var local = LocalVersionRaw();
            // FORK: cache-bust — GitHub's release-asset CDN can serve
            // the previous version.txt briefly after a clobber upload,
            // which reads as a phantom update right after restarting
            // into the new build.
            var remoteRaw = (await http.GetStringAsync(
                $"{ReleaseBase}/version.txt?cb={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}")).Trim();
            // Release version.txt: first line "<build> <sha>", the
            // remaining lines are the runtime stamp.
            var remoteLines = remoteRaw.Split('\n', 2);
            var remote = remoteLines[0].Trim();
            var remoteRuntime = remoteLines.Length > 1 ? remoteLines[1].Trim() : "";
            if (string.IsNullOrEmpty(remote) || !IsNewer(remote, local))
            {
                // Running the latest; any pending zip is stale (already
                // applied or superseded by a rollback) — drop it.
                ClearPending();
                return UpdateCheckResult.UpToDate;
            }

            if (_downloadedVersion != null && !IsNewer(remote, _downloadedVersion)
                && IsNewer(_downloadedVersion, local)
                && _downloadedZip != null && File.Exists(_downloadedZip))
            {
                // Pending is still the newest. Fire the events anyway:
                // after a restart this process has not shown the
                // restart button yet.
                UpdateReady?.Invoke();
                StatusChanged?.Invoke("Update downloaded");
                return UpdateCheckResult.UpdateReady;
            }

            if (!download)
            {
                UpdateAvailable?.Invoke();
                StatusChanged?.Invoke("Update available");
                return UpdateCheckResult.UpdateAvailable;
            }

            // Small update zip carries only our own files; it is
            // safe exactly when the runtime stamp (dependency and
            // runtime versions from deps.json, written by the
            // workflow) matches the local one. Any mismatch or
            // missing stamp falls back to the full zip.
            var zipName = ZipName;
            try
            {
                if (remoteRuntime.Length > 0 && LocalRuntimeStamp() == remoteRuntime)
                    zipName = UpdateZipName;
            }
            catch (Exception e)
            {
                Log.Debug(e, "Runtime stamp check failed; using full zip");
            }

            StatusChanged?.Invoke("Downloading update...");
            using (var resp = await http.GetAsync($"{ReleaseBase}/{zipName}", HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                // FORK: stream with progress — the zip is ~200 MB and a
                // bare "Downloading update..." gives no sign of life.
                var total = resp.Content.Headers.ContentLength;
                await using var fs = File.Create(ZipPath);
                await using var stream = await resp.Content.ReadAsStreamAsync();
                var buffer = new byte[128 * 1024];
                long done = 0;
                var lastPercent = -1;
                int read;
                while ((read = await stream.ReadAsync(buffer)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, read));
                    done += read;
                    if (total is > 0)
                    {
                        var percent = (int)(done * 100 / total.Value);
                        if (percent != lastPercent)
                        {
                            lastPercent = percent;
                            StatusChanged?.Invoke($"Downloading update... {percent}%");
                        }
                    }
                }
            }

            // FORK: if the zip actually contains the running build
            // (stale remote version.txt), there is no update — drop
            // it instead of offering a same-build restart loop.
            if (ArchiveVersion(ZipPath) is { } zipVersion && !IsNewer(zipVersion, local))
            {
                ClearPending();
                return UpdateCheckResult.UpToDate;
            }

            _downloadedZip = ZipPath;
            _downloadedVersion = remote;
            File.WriteAllText(PendingVersionPath, remote);
            UpdateReady?.Invoke();
            StatusChanged?.Invoke("Update downloaded");
            return UpdateCheckResult.UpdateReady;
        }
        catch (Exception e)
        {
            Log.Debug(e, "[FORK] Update check failed");
            // FORK: a failed re-check does not invalidate a pending
            // download — it is still ready to apply.
            LoadPending();
            if (_downloadedZip != null && File.Exists(_downloadedZip)
                && _downloadedVersion != null && IsNewer(_downloadedVersion, LocalVersionRaw()))
            {
                UpdateReady?.Invoke();
                return UpdateCheckResult.UpdateReady;
            }
            return UpdateCheckResult.Failed;
        }
    }

    public void ApplyAndRestart()
    {
        if (_downloadedZip == null || !File.Exists(_downloadedZip)) return;

        var appDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        var stageDir = Path.Combine(Path.GetTempPath(), "KikuVRCTan-update");
        if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
        Directory.CreateDirectory(stageDir);
        if (OperatingSystem.IsWindows())
        {
            ZipFile.ExtractToDirectory(_downloadedZip, stageDir);
        }
        else
        {
            using var fs = File.OpenRead(_downloadedZip);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            TarFile.ExtractToDirectory(gz, stageDir, overwriteFiles: true);
        }
        DeleteStaleFiles(appDir, stageDir);

        if (!OperatingSystem.IsWindows())
        {
            // FORK (linux): shell-script apply. The tarball never
            // contains config.json, and cp -a over the app folder
            // leaves config/addons untouched.
            var sh = Path.Combine(Path.GetTempPath(), "KikuVRCTan-apply-update.sh");
            File.WriteAllText(sh,
                "#!/bin/sh\n" +
                "sleep 3\n" +
                $"cp -a \"{stageDir}/.\" \"{appDir}/\"\n" +
                $"chmod +x \"{Path.Combine(appDir, AppExe)}\"\n" +
                $"nohup \"{Path.Combine(appDir, AppExe)}\" >/dev/null 2>&1 &\n" +
                $"rm -f \"{ZipPath}\" \"{PendingVersionPath}\"\n" +
                $"rm -rf \"{stageDir}\"\n" +
                "rm -f \"$0\"\n");
            Process.Start(new ProcessStartInfo("/bin/sh", $"\"{sh}\"")
                { UseShellExecute = false, CreateNoWindow = true });
            Environment.Exit(0);
            return;
        }

        var bat = Path.Combine(Path.GetTempPath(), "KikuVRCTan-apply-update.bat");
        File.WriteAllText(bat,
            "@echo off\r\n" +
            "timeout /t 3 /nobreak >nul\r\n" +
            $"robocopy \"{stageDir}\" \"{appDir}\" /E /XF config.json >nul\r\n" +
            // FORK: one-time rename cleanup — the exe used to be
            // KikitanTranslator.exe; delete the stale copy so it
            // can't be launched by mistake after the update.
            $"del \"{Path.Combine(appDir, "KikitanTranslator.exe")}\" >nul 2>&1\r\n" +
            $"start \"\" \"{Path.Combine(appDir, AppExe)}\"\r\n" +
            $"del \"{ZipPath}\" >nul 2>&1\r\n" +
            $"del \"{PendingVersionPath}\" >nul 2>&1\r\n" +
            $"rmdir /s /q \"{stageDir}\"\r\n" +
            "del \"%~f0\"\r\n");

        // Launch cmd directly hidden: starting the .bat through the
        // shell association flashes a console window, which looks
        // suspicious for an updater.
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{bat}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
        Environment.Exit(0);
    }

    // FORK: manifest cleanup — delete files the previous release shipped
    // but this one doesn't (stale files otherwise linger forever, e.g. the
    // overlay exe at the root after it moved to overlay/). Only paths listed
    // in the old manifest are ever deleted, so user files in the folder are
    // never touched. Skipped when either manifest is missing (installs that
    // predate manifests get no cleanup — only the one-time item below).
    private static void DeleteStaleFiles(string appDir, string stageDir)
    {
        var oldManifest = Path.Combine(appDir, "manifest.txt");
        var newManifest = Path.Combine(stageDir, "manifest.txt");
        if (File.Exists(oldManifest) && File.Exists(newManifest))
        {
            var fresh = new HashSet<string>(
                File.ReadAllLines(newManifest), StringComparer.OrdinalIgnoreCase);
            foreach (var entry in File.ReadAllLines(oldManifest))
            {
                var rel = entry.Trim().Replace('\\', '/');
                if (rel.Length == 0 || rel == "manifest.txt" || rel == "config.json"
                    || fresh.Contains(rel))
                    continue;

                var full = Path.GetFullPath(Path.Combine(
                    appDir, rel.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(appDir + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))
                    continue; // entry escapes the app folder; never delete it

                try
                {
                    if (File.Exists(full)) File.Delete(full);
                }
                catch (Exception e)
                {
                    Log.Debug(e, "[FORK] Could not delete stale shipped file {File}", rel);
                }
            }
        }

    }

    // FORK: version.txt inside a downloaded archive, or null if absent.
    private static string? ArchiveVersion(string archivePath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var zip = ZipFile.OpenRead(archivePath);
                var entry = zip.GetEntry("version.txt");
                if (entry == null) return null;
                using var reader = new StreamReader(entry.Open());
                return reader.ReadToEnd().Trim();
            }
            using var fs = File.OpenRead(archivePath);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var tar = new TarReader(gz);
            while (tar.GetNextEntry() is { } entry)
            {
                if (entry.Name is not ("version.txt" or "./version.txt")) continue;
                if (entry.DataStream == null) return null;
                using var reader = new StreamReader(entry.DataStream);
                return reader.ReadToEnd().Trim();
            }
            return null;
        }
        catch { return null; }
    }

    // FORK: version.txt is "<build> <full SHA>", build = commit
    // count, monotonic along the branch. Old builds wrote the SHA
    // alone (build 0). Ordering by build number means a stale
    // remote version.txt (older build) never reads as an update.
    private static (long Build, string Sha) ParseVersion(string version)
    {
        var parts = version.Trim().Split(' ', 2);
        return parts.Length == 2 && long.TryParse(parts[0], out var build)
            ? (build, parts[1].Trim())
            : (0, version.Trim());
    }

    private static bool IsNewer(string candidate, string current)
    {
        var (candidateBuild, candidateSha) = ParseVersion(candidate);
        var (currentBuild, currentSha) = ParseVersion(current);
        if (ChannelSwitch && candidateSha != currentSha) return true;
        if (candidateBuild != currentBuild) return candidateBuild > currentBuild;
        // Same build number: only a different SHA with no build
        // number on either side (pre-build-number builds) counts.
        return candidateBuild == 0 && candidateSha != currentSha;
    }

    private static string LocalVersionRaw()
    {
        // Version lives in the exe (informational version "<build>+<sha>",
        // set by the workflow), like plugin.yml inside a jar. version.txt
        // beside the exe is the pre-embedding fallback.
        var info = System.Reflection.Assembly.GetExecutingAssembly()
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        // SDK defaults such as "2.1.0+sha" have no commit count;
        // parsing one as build 0 makes the installed release look
        // newer than itself (update loop). Fall back to version.txt.
        if (info != null && info.Contains('+'))
        {
            var embedded = info.Replace('+', ' ');
            if (ParseVersion(embedded).Build > 0) return embedded;
        }
        var path = Path.Combine(AppContext.BaseDirectory, "version.txt");
        return File.Exists(path) ? File.ReadAllText(path).Trim() : "unknown";
    }

    // Runtime stamp computed from files already beside the exe:
    // non-project library versions from deps.json plus hashes of
    // the loose native payloads deps.json does not version. Must
    // match the workflow's stamp generation exactly.
    private static string? LocalRuntimeStamp()
    {
        try
        {
            var depsPath = Path.Combine(AppContext.BaseDirectory, "KikuVRCTan.deps.json");
            using var deps = System.Text.Json.JsonDocument.Parse(File.ReadAllText(depsPath));
            var stamp = new List<string>();
            foreach (var library in deps.RootElement.GetProperty("libraries").EnumerateObject())
            {
                if (library.Value.TryGetProperty("type", out var type)
                    && type.GetString() != "project")
                    stamp.Add(library.Name);
            }
            stamp.Sort(StringComparer.Ordinal);
            foreach (var payload in new[] { "libcurl.dll", "libcurl.so", "cacert.pem", "silero_vad.onnx" })
            {
                var path = Path.Combine(AppContext.BaseDirectory, payload);
                if (!File.Exists(path)) continue;
                using var stream = File.OpenRead(path);
                var hash = System.Security.Cryptography.SHA256.HashData(stream);
                stamp.Add($"{payload}={Convert.ToHexString(hash)}");
            }
            return string.Join("\n", stamp);
        }
        catch (Exception e)
        {
            Log.Debug(e, "Local runtime stamp failed; using full zip");
            return null;
        }
    }

    // FORK: local version SHA (or "unknown"); title bar shows short form.
    internal static string LocalVersion() => ParseVersion(LocalVersionRaw()).Sha;
}
