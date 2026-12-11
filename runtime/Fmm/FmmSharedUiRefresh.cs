using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FootballEditor.Plugins;
using FootballEditor.Services;
using FootballEditor.Services.Mods.Packages;
using FootballEditor.Services.TypeInfo;
using Frostbite.Core;
using Frostbite.Profiles;
using Frostbite.Profiles.Detection;

namespace OfflineTeamBuilderRuntime;

internal static class FmmSharedUiRefresh
{
    internal const string FileName = "TeamBuilderSharedUi-Auto.mod";
    private const string Title = "Offline TeamBuilder Shared UI (Automatic)";
    private const string Recipe = PluginIdentity.Version + "-fmm.1";
    private sealed record State(string Source, string Package, string[] Menus);

    internal static void OnManagerStartup()
    {
        if (!string.Equals(Path.GetFileName(Environment.ProcessPath), "FootballModManager.exe", StringComparison.OrdinalIgnoreCase) ||
            !FmmArtworkRefresh.SupportsManagerVersion())
            return;
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ace",
            "OfflineTeamBuilder", "FmmSharedUi");
        try
        {
            var settings = new EditorSettingsStore(EditorSettingsStore.DefaultPath).Load();
            if (!settings.GameDirectories.TryGetValue(FmmArtworkRefresh.GameId, out string game))
                return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            string message = Task.Run(() => RefreshAsync(data, ModLibrary.DefaultRoot, game,
                () => !FmmArtworkRefresh.AnotherGameOrManagerIsOpen(), timeout.Token)).GetAwaiter().GetResult();
            Directory.CreateDirectory(data);
            File.WriteAllText(Path.Combine(data, "status.txt"), message);
        }
        catch (Exception ex) { Trace.TraceError("Offline TeamBuilder Shared UI: " + ex); }
    }

    internal static async Task<string> RefreshAsync(string data, string libraryRoot, string game,
        Func<bool> canUpdate, CancellationToken token)
    {
        string id = FmmArtworkRefresh.GameId;
        string libraryFile = Path.Combine(libraryRoot, id, "library.json");
        if (!File.Exists(libraryFile) || !canUpdate()) return "No FMM library to refresh, or a game or another FMM window is open.";
        string libraryHash = Digest(libraryFile);
        var library = ModLibrary.Load(id, libraryRoot);
        if (library.Recovered != null) return "FMM is recovering its library. Shared UI refresh skipped.";
        var generated = Find(library.Mods, FileName);
        if (generated != null)
        {
            using var existing = ModPackage.Open(library.PathOf(generated));
            if (existing.Info.Name != Title || existing.Info.Author != PluginIdentity.Authors)
                return $"The filename {FileName} belongs to another mod.";
        }

        var baseMod = Find(library.Enabled, FmmArtworkRefresh.BaseFileName);
        var others = library.Enabled.Where(mod => mod != baseMod && mod != generated).ToArray();
        var pack = library.ActivePack.Name;
        long? gameBuild = ModPackageExporter.ReadGameBuild(game);
        if (baseMod == null || others.Length == 0 || gameBuild != FmmArtworkRefresh.SupportedGameBuild)
        {
            DisableGenerated(library, generated);
            return $"Shared UI is inactive for {pack}. A supported game build, the base TeamBuilder mod and another enabled mod are required.";
        }

        var sources = library.Enabled.Where(mod => mod != generated).Select(library.PathOf).ToArray();
        string fingerprint = Fingerprint(pack, sources, game);
        Directory.CreateDirectory(data);
        string statePath = Path.Combine(data, "state.json");
        State state = ReadState(statePath);
        if (generated != null && state?.Source == fingerprint && state.Menus != null &&
            state.Package == Digest(library.PathOf(generated)))
        {
            EnableForActivePack(library, generated);
            return Report($"Cached Shared UI for {pack}.", state.Menus);
        }

        string staging = Path.Combine(data, "prepare");
        Directory.CreateDirectory(staging);
        string output = Path.Combine(staging, FileName);
        var packages = new List<ModPackage>();
        try
        {
            foreach (var source in others)
                packages.Add(ModPackage.Open(library.PathOf(source)));
            using var teamBuilder = ModPackage.Open(library.PathOf(baseMod));
            string installedVersion = teamBuilder.Info.Version;
            if (teamBuilder.Info.Name != "Offline TeamBuilder" || teamBuilder.Info.Author != PluginIdentity.Authors ||
                (installedVersion != PluginIdentity.Version &&
                    !installedVersion.StartsWith(PluginIdentity.Version + "-", StringComparison.Ordinal)))
                throw new IOException($"The active base mod does not match Offline TeamBuilder {PluginIdentity.Version}.");
            var profiles = KnownProfiles.CreateRegistry();
            var request = new GameSessionRequest(game, new GameId(id), new AssetIndexCache(AssetIndexCache.DefaultDirectory));
            var opened = await GameSession.OpenAsync(profiles, new GameInstallationDetector(profiles), request, null, token);
            using var session = opened.Value;
            if (session == null) throw new IOException("FMM could not open the installed CFB 27 data.");
            var ebx = EbxAccess.Load(session, TypeInfoStore.CreateDefault()).Value;
            if (ebx == null) throw new IOException("FMM could not load the CFB 27 type information.");
            var info = new ModPackageInfo
            {
                Name = Title, Author = PluginIdentity.Authors, Version = PluginIdentity.Version,
                Icon = TeamBuilderBranding.ReadIcon(),
                Description = $"Generated TeamBuilder menu compatibility for the saved FMM pack {pack}."
            };
            var menus = await FmmSharedUiBuilder.BuildAsync(session, ebx, teamBuilder, packages, output, info, token);
            if (!canUpdate() || Digest(libraryFile) != libraryHash)
                return "FMM's saved load order or its files changed during preparation. Reopen FMM to rebuild Shared UI.";
            if (Fingerprint(pack, sources, game) != fingerprint)
                throw new IOException("A game or mod file changed during preparation. Reopen FMM to retry.");
            if (menus.Length == 0)
            {
                DisableGenerated(library, generated);
                return $"Shared UI is inactive for {pack}. Its menus don't need a TeamBuilder patch.";
            }

            string checksum = Digest(output);
            if (generated == null)
            {
                library.Add(output);
                generated = Find(library.Mods, FileName) ?? throw new IOException("FMM did not register the generated mod.");
            }
            else
            {
                string destination = library.PathOf(generated);
                string pending = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.Copy(output, pending);
                    File.Replace(pending, destination, null);
                }
                finally { File.Delete(pending); }
            }
            if (Digest(library.PathOf(generated)) != checksum)
                throw new IOException("The installed Shared UI package does not match the checked export.");

            EnableForActivePack(library, generated);
            WriteState(statePath, new State(fingerprint, checksum, menus));
            return Report($"Generated Shared UI for {pack}.", menus);
        }
        catch (Exception ex)
        {
            if (canUpdate() && Digest(libraryFile) == libraryHash) DisableGenerated(library, generated);
            return "Shared UI could not prepare the selected menus. " + ex.Message;
        }
        finally
        {
            foreach (var package in packages) package.Dispose();
            File.Delete(output);
        }
    }

    private static void EnableForActivePack(ModLibrary library, LibraryMod generated)
    {
        var prior = library.Enabled.FirstOrDefault();
        bool offPack = RemoveFromOtherPacks(library, generated);
        if (prior == generated && !offPack) return;
        library.SetEnabled(generated, true);
        library.MoveTo(generated, 0);
        library.Save();
    }

    private static void DisableGenerated(ModLibrary library, LibraryMod generated)
    {
        if (generated == null) return;
        bool wasEnabled = generated.Enabled;
        library.SetEnabled(generated, false);
        bool offPack = RemoveFromOtherPacks(library, generated);
        if (wasEnabled || offPack) library.Save();
    }

    private static bool RemoveFromOtherPacks(ModLibrary library, LibraryMod generated)
    {
        bool removed = false;
        foreach (var pack in library.Packs.Where(pack => pack != library.ActivePack))
            removed |= pack.Mods.RemoveAll(name => name.Equals(generated.FileName, StringComparison.OrdinalIgnoreCase)) > 0;
        return removed;
    }

    private static LibraryMod Find(IEnumerable<LibraryMod> mods, string name) =>
        mods.SingleOrDefault(mod => mod.FileName.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string Fingerprint(string pack, IEnumerable<string> sources, string game)
    {
        var properties = sources.Append(Path.Combine(game, "Data", "layout.toc")).Select(path =>
        {
            var file = new FileInfo(path);
            return $"{file.FullName}\t{file.Length}\t{file.LastWriteTimeUtc.Ticks}";
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Recipe + "\n" + pack + "\n" +
            string.Join("\n", properties))));
    }

    private static string Report(string heading, IEnumerable<string> menus) =>
        heading + Environment.NewLine + string.Join(Environment.NewLine, menus);

    private static string Digest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static State ReadState(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<State>(File.ReadAllText(path)); }
        catch (JsonException) { return null; }
    }

    private static void WriteState(string path, State state)
    {
        string pending = path + ".tmp";
        try
        {
            File.WriteAllText(pending, JsonSerializer.Serialize(state));
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }
}
