// FORK: optional local-feature packs ("addons"), downloaded only when
// the user clicks Download in Settings — the base install stays
// online-only and minimal. A pack is a folder addons/<id> beside the
// exe holding its files plus a pack.json marker written last; the
// updater only deletes files in its manifest, so packs survive updates.
// Files download individually from their upstream URLs (Hugging Face,
// NuGet) and are SHA-256 verified before being moved into place.

using System.IO.Compression;
using System.Security.Cryptography;
using Serilog;

namespace KikitanTranslator.Addons;

public sealed record PackFile(
    string Name,        // file name inside the pack folder
    string Url,         // where to download it (a .nupkg/zip when ZipEntry is set)
    string Sha256,      // expected hash of the extracted file
    long DownloadBytes, // approximate download size, for progress
    string? ZipEntry = null);

public sealed class AddonPack
{
    public string Id { get; }
    public string DisplayName { get; }
    public IReadOnlyList<PackFile> Files { get; }
    public string Dir => Path.Combine(AppContext.BaseDirectory, "addons", Id);

    private string MarkerPath => Path.Combine(Dir, "pack.json");

    public AddonPack(string id, string displayName, IReadOnlyList<PackFile> files)
    {
        Id = id;
        DisplayName = displayName;
        Files = files;
    }

    public long TotalDownloadBytes => Files.Sum(f => f.DownloadBytes);

    // Marker carries the pack id (which embeds the version for the
    // Bergamot engine), so an app update expecting a newer pack reads
    // as not installed and re-downloads instead of loading stale dlls.
    public bool IsInstalled =>
        File.Exists(MarkerPath)
        && File.ReadAllText(MarkerPath).Contains($"\"{Id}\"")
        && Files.All(f => File.Exists(Path.Combine(Dir, f.Name)));

    public string FilePath(string name) => Path.Combine(Dir, name);

    // Downloads whatever is missing (files already present with a
    // matching hash are kept, so an interrupted download resumes and a
    // migrated model is not fetched again), then writes the marker.
    public async Task InstallAsync(IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Dir);
        long done = 0;
        foreach (var file in Files)
        {
            var dest = FilePath(file.Name);
            if (File.Exists(dest) && await HashMatchesAsync(dest, file.Sha256, ct))
            {
                done += file.DownloadBytes;
                progress?.Report((double)done / TotalDownloadBytes);
                continue;
            }

            Log.Information("[ADDON] Downloading {Pack}/{File} from {Url}", Id, file.Name, file.Url);
            var temp = dest + ".tmp";
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            await using (var source = await http.GetStreamAsync(file.Url, ct))
            {
                if (file.ZipEntry == null)
                {
                    await CopyWithProgressAsync(source, temp, file.DownloadBytes,
                        n => progress?.Report((double)(done + n) / TotalDownloadBytes), ct);
                }
                else
                {
                    // Small archives only (the sherpa-onnx NuGet package):
                    // buffer, then extract the one entry we need.
                    var zipTemp = temp + ".zip";
                    await CopyWithProgressAsync(source, zipTemp, file.DownloadBytes,
                        n => progress?.Report((double)(done + n) / TotalDownloadBytes), ct);
                    using var zip = ZipFile.OpenRead(zipTemp);
                    var entry = zip.GetEntry(file.ZipEntry)
                        ?? throw new InvalidOperationException($"{file.ZipEntry} not in {file.Url}");
                    entry.ExtractToFile(temp, overwrite: true);
                    File.Delete(zipTemp);
                }
            }

            if (!await HashMatchesAsync(temp, file.Sha256, ct))
            {
                File.Delete(temp);
                throw new InvalidOperationException($"SHA-256 mismatch for {file.Name}");
            }
            File.Move(temp, dest, overwrite: true);
            done += file.DownloadBytes;
            progress?.Report((double)done / TotalDownloadBytes);
        }

        await File.WriteAllTextAsync(MarkerPath,
            $$"""{"id":"{{Id}}","installed":"{{DateTime.UtcNow:O}}"}""", ct);
        Log.Information("[ADDON] Installed {Pack}", Id);
    }

    public void Remove()
    {
        // A dll loaded this session (Bergamot engine) is locked and
        // its file survives until restart; delete what we can and the
        // marker regardless, so the next use re-downloads/verifies.
        if (Directory.Exists(Dir))
        {
            foreach (var file in Directory.EnumerateFiles(Dir, "*", SearchOption.AllDirectories))
            {
                try { File.Delete(file); }
                catch (Exception ex) { Log.Warning(ex, "[ADDON] Could not delete {File}", file); }
            }
            try { Directory.Delete(Dir, recursive: true); }
            catch (Exception ex) { Log.Warning(ex, "[ADDON] Could not delete {Dir}", Dir); }
        }
        Log.Information("[ADDON] Removed {Pack}", Id);
    }

    private static async Task CopyWithProgressAsync(
        Stream source, string dest, long expectedBytes, Action<long> onBytes, CancellationToken ct)
    {
        await using var file = File.Create(dest);
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await file.WriteAsync(buffer.AsMemory(0, read), ct);
            total += read;
            onBytes(Math.Min(total, expectedBytes));
        }
    }

    private static async Task<bool> HashMatchesAsync(string path, string expectedHex, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).Equals(expectedHex, StringComparison.OrdinalIgnoreCase);
    }
}

public static class AddonPacks
{
    // SenseVoice Small int8 (vanilla, not the Cantonese finetune) plus
    // the sherpa-onnx native library. The managed sherpa-onnx assembly
    // and onnxruntime stay in the base install (Silero VAD needs
    // onnxruntime anyway); only the recognizer-specific native and the
    // model are opt-in.
    public static readonly AddonPack SenseVoice = new(
        "sensevoice",
        "SenseVoice (local recognizer)",
        [
            // FORK: sherpa native is per-OS; the model/tokens are shared.
            OperatingSystem.IsWindows()
                ? new PackFile(
                    "sherpa-onnx-c-api.dll",
                    "https://api.nuget.org/v3-flatcontainer/org.k2fsa.sherpa.onnx.runtime.win-x64/2.0.4/org.k2fsa.sherpa.onnx.runtime.win-x64.2.0.4.nupkg",
                    "ed3560d8abd22766f97c873c00e51701fa92be2a2b9a20646e21a8cde681fb6a",
                    9_050_858,
                    ZipEntry: "runtimes/win-x64/native/sherpa-onnx-c-api.dll")
                : new PackFile(
                    "libsherpa-onnx-c-api.so",
                    "https://api.nuget.org/v3-flatcontainer/org.k2fsa.sherpa.onnx.runtime.linux-x64/2.0.4/org.k2fsa.sherpa.onnx.runtime.linux-x64.2.0.4.nupkg",
                    "948c81be6ea25c9ebe90ba1efe597a499f694c857da109ce12cc59c22daa5648",
                    11_713_039,
                    ZipEntry: "runtimes/linux-x64/native/libsherpa-onnx-c-api.so"),
            new PackFile(
                "model.int8.onnx",
                "https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/model.int8.onnx",
                "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51",
                239_233_841),
            new PackFile(
                "tokens.txt",
                "https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/main/tokens.txt",
                "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc",
                315_894),
        ]);

    // Bergamot engine dlls (Tarjamot + deps). Managed assemblies the
    // host is compiled against but the base zip excludes
    // (ExcludeAssets=runtime); they download with the first Bergamot
    // pair and a resolving handler loads them from the pack folder —
    // no reflection in call paths. Id embeds the Tarjamot version:
    // bump both together.
    public static readonly AddonPack BergamotEngine = new(
        "bergamot-engine-0.1.29",
        "Bergamot (local translator)",
        [
            new PackFile(
                "Tarjamot.dll",
                "https://api.nuget.org/v3-flatcontainer/tarjamot/0.1.29/tarjamot.0.1.29.nupkg",
                "36e6c6b9b2bdd6403e7981b29ca510a06c668b2e872e2e6bb3243221152dbdab",
                273_636,
                ZipEntry: "lib/net10.0/Tarjamot.dll"),
            new PackFile(
                "System.Numerics.Tensors.dll",
                "https://api.nuget.org/v3-flatcontainer/system.numerics.tensors/10.0.13/system.numerics.tensors.10.0.13.nupkg",
                "93b9f90181b475e4abdb2ad66561c9472d7da97ba9e9576c016402ad6e6a4cf6",
                768_055,
                ZipEntry: "lib/net10.0/System.Numerics.Tensors.dll"),
            new PackFile(
                "ZstdSharp.dll",
                "https://api.nuget.org/v3-flatcontainer/zstdsharp.port/0.8.8/zstdsharp.port.0.8.8.nupkg",
                "b285bb9f59928becb8e048bf2a75e872f6555f8773d7b72386a9f77f447f425c",
                1_389_022,
                ZipEntry: "lib/net9.0/ZstdSharp.dll"),
        ]);

    public static readonly IReadOnlyList<AddonPack> All = [SenseVoice, BergamotEngine];

    // The first SenseVoice build auto-downloaded the model into
    // models/sense-voice. Adopt those files into the pack folder so
    // installing the pack only fetches the small native library.
    public static void MigrateLegacySenseVoiceModel()
    {
        try
        {
            var legacyDir = Path.Combine(AppContext.BaseDirectory, "models", "sense-voice");
            if (!Directory.Exists(legacyDir) || SenseVoice.IsInstalled) return;
            Directory.CreateDirectory(SenseVoice.Dir);
            foreach (var name in new[] { "model.int8.onnx", "tokens.txt" })
            {
                var from = Path.Combine(legacyDir, name);
                var to = SenseVoice.FilePath(name);
                if (File.Exists(from) && !File.Exists(to)) File.Move(from, to);
            }
            if (!Directory.EnumerateFileSystemEntries(legacyDir).Any())
                Directory.Delete(legacyDir);
            Log.Information("[ADDON] Adopted legacy SenseVoice model into pack folder");
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[ADDON] Legacy SenseVoice model migration failed");
        }
    }
}
