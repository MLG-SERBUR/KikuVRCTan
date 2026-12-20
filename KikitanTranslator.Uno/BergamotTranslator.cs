// FORK: local Bergamot (Firefox Translations) translator via Tarjamot,
// a pure-.NET reimplementation of the Bergamot engine — no native code.
// Tarjamot targets .NET 10 only, so this lives in the Uno host, not
// Base (net9.0). The engine dlls are an addon pack
// (AddonPacks.BergamotEngine) downloaded beside the exe on first use —
// the base zip excludes them — so BergamotTranslator itself references
// no Tarjamot types and only touches BergamotEngine once the pack is
// installed; a resolving handler then loads the dlls from beside the
// exe (they are absent from deps.json), no reflection in call paths.
// Models are per language pair (17-55 MB int8 each, pivoting through
// English for non-English pairs) and download on first use into
// addons/bergamot/models, so only pairs actually used are fetched.
// One shared LocalTranslator serves both pipelines and the interim
// lane; translations are serialized through a gate because concurrent
// use of one LocalTranslator is not documented as safe.

using System.Runtime.Loader;
using KikitanTranslator.Addons;
using KikitanTranslator.Base.Translators;
using Serilog;
using Tarjamot;

namespace KikitanTranslator.Uno;

public sealed class BergamotTranslator : ITranslator
{
    // The engine dlls are excluded from the base zip, so they are not
    // in deps.json and default probing will not find them beside the
    // exe. This resolving handler loads them from there once the pack
    // is downloaded; it never fires for users who never select
    // Bergamot, and call sites stay ordinary typed calls.
    static BergamotTranslator()
    {
        AssemblyLoadContext.Default.Resolving += (context, name) =>
        {
            if (name.Name is not ("Tarjamot" or "ZstdSharp" or "System.Numerics.Tensors"))
                return null;
            var path = Path.Combine(AppContext.BaseDirectory, name.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
    }

    public static string ModelsDir =>
        Path.Combine(AppContext.BaseDirectory, "addons", "bergamot", "models");

    // Status lines for the UI ("Downloading Bergamot models…" etc.).
    public static event Action<string>? StatusChanged;

    // FORK: user option (Addons tab). Off = engine + pairs download
    // only from the Download button there; translations skip and the
    // UI warns while the configured pair is missing.
    public static bool AutoDownload { get; set; } = true;

    public static bool EngineInstalled => AddonPacks.BergamotEngine.IsInstalled;

    // Pairs with a completed install on disk, for the addons UI.
    public static IReadOnlyList<string> InstalledPairs()
    {
        if (!Directory.Exists(ModelsDir)) return [];
        return Directory.GetDirectories(ModelsDir)
            .Where(d => File.Exists(Path.Combine(d, "manifest.json")))
            .Select(Path.GetFileName)
            .Where(n => n != null)
            .Select(n => n!)
            .Order()
            .ToArray();
    }

    public static long InstalledBytes() =>
        Directory.Exists(ModelsDir)
            ? Directory.EnumerateFiles(ModelsDir, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length)
            : 0;

    // Deletes every downloaded pair and the engine dlls beside the
    // exe. A dll loaded this session is locked and survives until
    // restart (the pack marker still goes, so next use re-verifies).
    public static void RemoveAll()
    {
        BergamotEngine.Reset();
        if (Directory.Exists(ModelsDir)) Directory.Delete(ModelsDir, recursive: true);
        AddonPacks.BergamotEngine.Remove();
    }

    // Config language code -> Bergamot code. Firefox models use
    // zh-Hans/zh-Hant and nb; everything else in our lists matches.
    public static string MapCode(string code) => code switch
    {
        "zh" => "zh-Hans",
        "no" => "nb",
        _ => code.Split('-', '_')[0],
    };

    // Languages in our source/target lists with no Bergamot pair
    // (checked against Mozilla's catalog 2026-12-20).
    private static readonly HashSet<string> Unsupported =
        ["hy", "kk", "km", "lo", "mk", "mn", "ne", "or", "pa", "si", "uz"];

    public static bool IsSupported(string source, string target) =>
        !Unsupported.Contains(source.Split('-', '_')[0])
        && !Unsupported.Contains(target.Split('-', '_')[0]);

    // Pair folders a configured language pair needs, both directions
    // (mic and incoming run opposite ways; non-English pivots).
    public static string[] NeededPairs(string source, string target)
    {
        var from = MapCode(source);
        var to = MapCode(target);
        if (from == to) return [];
        string[] Route(string a, string b) =>
            a == "en" ? [$"en-{b}"] : b == "en" ? [$"{a}-en"] : [$"{a}-en", $"en-{b}"];
        return Route(from, to).Concat(Route(to, from)).Distinct().ToArray();
    }

    public static bool IsPairDownloaded(string source, string target)
    {
        var installed = InstalledPairs();
        return NeededPairs(source, target).All(installed.Contains);
    }

    // Downloads the engine pack and the pairs a route needs (both
    // directions of the configured pair, since mic and incoming run
    // opposite ways) in the background. Translations return null
    // until ready.
    public static void Prewarm(string source, string target)
    {
        _ = EnsureRouteAsync(MapCode(source), MapCode(target));
        _ = EnsureRouteAsync(MapCode(target), MapCode(source));
    }

    // Manual download from the addons UI; ignores AutoDownload.
    public static async Task DownloadPairAsync(string source, string target)
    {
        await EnsureRouteAsync(MapCode(source), MapCode(target), force: true);
        await EnsureRouteAsync(MapCode(target), MapCode(source), force: true);
    }

    private static readonly HashSet<string> EnsuringRoutes = [];

    private static async Task EnsureRouteAsync(string from, string to, bool force = false)
    {
        if (from == to) return;
        var route = $"{from}->{to}";
        lock (EnsuringRoutes)
        {
            if (BergamotEngine.IsRouteReady(route) || !EnsuringRoutes.Add(route)) return;
        }
        try
        {
            if (!EngineInstalled)
            {
                if (!AutoDownload && !force)
                {
                    Log.Information("[BERGAMOT] Engine pack not downloaded and auto-download is off");
                    return;
                }
                StatusChanged?.Invoke("Downloading Bergamot models…");
                await AddonPacks.BergamotEngine.InstallAsync();
            }
            await BergamotEngine.EnsureRouteAsync(from, to, AutoDownload, force,
                msg => StatusChanged?.Invoke(msg));
        }
        catch (Exception e)
        {
            Log.Error(e, "[BERGAMOT] Download failed for {Route}", route);
            StatusChanged?.Invoke("Bergamot model download failed");
        }
        finally
        {
            lock (EnsuringRoutes) EnsuringRoutes.Remove(route);
        }
    }

    public string? Translate(string text, string source, string target)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var from = MapCode(source);
        var to = MapCode(target);
        if (from == to) return text;
        if (!IsSupported(source, target))
        {
            Log.Warning("[BERGAMOT] Unsupported language pair {Source} -> {Target}", source, target);
            return null;
        }
        if (!EngineInstalled || !BergamotEngine.IsRouteReady($"{from}->{to}"))
        {
            // First use (or models were removed): download in the
            // background and skip this one; later calls succeed.
            _ = EnsureRouteAsync(from, to);
            return null;
        }
        return BergamotEngine.Translate(text, from, to);
    }

    // The shared translator outlives individual instances (final,
    // interim, and manual sends each create their own wrapper).
    public void Dispose() { }
}

// Everything that touches Tarjamot types. Only entered once the engine
// pack dlls sit beside the exe, so JIT never resolves Tarjamot from a
// missing file. IsRouteReady/Reset are safe before that: they touch
// only BCL types, and their methods JIT independently.
internal static class BergamotEngine
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly HashSet<string> ReadyRoutes = [];
    private static TranslationModelStore? _store;
    private static LocalTranslator? _translator;
    private static TranslationModelCatalog? _catalog;

    private static TranslationModelStore Store =>
        _store ??= new TranslationModelStore(BergamotTranslator.ModelsDir, Http);

    public static bool IsRouteReady(string route)
    {
        lock (ReadyRoutes) return ReadyRoutes.Contains(route);
    }

    public static void Reset()
    {
        Gate.Wait();
        try
        {
            _translator?.Dispose();
            _translator = null;
            lock (ReadyRoutes) ReadyRoutes.Clear();
        }
        finally { Gate.Release(); }
    }

    public static async Task EnsureRouteAsync(string from, string to,
        bool autoDownload, bool force, Action<string> status)
    {
        _catalog ??= await TranslationModelCatalog.LoadAsync(Http, TranslationPlatform.Desktop);
        var pairs = _catalog.FindRoute(from, to);
        if (pairs == null)
        {
            Log.Warning("[BERGAMOT] No model route for {From} -> {To}", from, to);
            return;
        }
        var missing = pairs.Where(p => !Store.IsInstalled(p, _catalog.GetFiles(p))).ToArray();
        if (missing.Length > 0 && !autoDownload && !force)
        {
            Log.Information("[BERGAMOT] Pair {From}->{To} not downloaded and auto-download is off", from, to);
            return;
        }
        if (missing.Length > 0)
        {
            status("Downloading Bergamot models…");
            foreach (var pair in missing)
            {
                Log.Information("[BERGAMOT] Downloading model pair {Pair}", pair);
                await Store.InstallAsync(pair, _catalog.GetFiles(pair), null);
            }
            status("Bergamot models ready");
        }
        lock (ReadyRoutes) ReadyRoutes.Add($"{from}->{to}");
    }

    public static string? Translate(string text, string from, string to)
    {
        Gate.Wait();
        try
        {
            _translator ??= new LocalTranslator(Store);
            return _translator.TranslateAsync(from, to, text).GetAwaiter().GetResult();
        }
        catch (Exception e)
        {
            Log.Error(e, "[BERGAMOT] Translation failed {From} -> {To}", from, to);
            return null;
        }
        finally { Gate.Release(); }
    }
}
