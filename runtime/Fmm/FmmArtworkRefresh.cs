using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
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

internal static class FmmArtworkRefresh
{
    internal const string GameId = "cfb27";
    internal const long SupportedGameBuild = 4343401;
    internal const string BaseFileName = "OfflineTeamBuilder-" + PluginIdentity.Version + ".mod";
    private const string BaseHash = "13E8B1BB5459D578223738950E7655455BDA6E91F01371FA4405D6DB15F23DB2";
    private const string BaseTitle = "Offline TeamBuilder";
    internal static bool SupportsManagerVersion() =>
        PluginApi.HostVersion.ToString(3) is "0.1.726" or "0.1.736";
    private sealed record State(string InputSha, string PackageSha, string PreviousSha, string Path, string Branding = null);

    internal static void OnManagerStartup()
    {
        if (!string.Equals(Path.GetFileName(Environment.ProcessPath), "FootballModManager.exe", StringComparison.OrdinalIgnoreCase))
            return;

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string data = Path.Combine(local, "Ace", "OfflineTeamBuilder");
        string stateFile = Path.Combine(data, "FmmArtwork", "state.json");
        if (!Directory.Exists(Path.Combine(data, "Artwork")) && !File.Exists(stateFile))
            return;

        string message;
        try
        {
            if (!SupportsManagerVersion())
                throw new InvalidOperationException("Startup artwork refresh is verified for FMM 0.1.726 and 0.1.736.");

            var settings = new EditorSettingsStore(EditorSettingsStore.DefaultPath).Load();
            if (!settings.GameDirectories.TryGetValue(GameId, out string game))
                return; // FMM has not opened this game yet.

            string converter = Path.Combine(AppContext.BaseDirectory, "Plugins", "FrostyConverter", "FootballEditor.FrostyConverter.dll");
            if (AssemblyName.GetAssemblyName(converter).Version?.ToString(3) != PluginApi.HostVersion.ToString(3))
                throw new InvalidOperationException("FMM and its converter are from different builds. Close all FMM windows and reopen FMM.");
            string plugin = typeof(FbaeRuntimePlugin).Assembly.Location;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            message = Task.Run(() => RefreshAsync(data, ModLibrary.DefaultRoot, game, converter, plugin,
                () => !AnotherGameOrManagerIsOpen(), timeout.Token)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            message = "Artwork refresh skipped. The last usable package is still available. " + ex.Message;
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(stateFile));
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(stateFile), "status.txt"), message);
        }
        catch (IOException ex) { Trace.TraceWarning(ex.Message); }
        catch (UnauthorizedAccessException ex) { Trace.TraceWarning(ex.Message); }
    }

    internal static bool AnotherGameOrManagerIsOpen()
    {
        foreach (string name in new[] { "CollegeFB27", "FootballModManager" })
            foreach (var process in Process.GetProcessesByName(name))
                using (process)
                    if (process.Id != Environment.ProcessId)
                        return true;
        return false;
    }

    internal static async Task<string> RefreshAsync(string dataRoot, string libraryRoot, string game, string converterAssembly,
        string pluginPath, Func<bool> safeToReplace, CancellationToken cancellationToken)
    {
        if (!File.Exists(Path.Combine(libraryRoot, GameId, "library.json")))
            return $"Import {BaseFileName} once to enable artwork refresh.";
        var library = ModLibrary.Load(GameId, libraryRoot);
        if (library.Recovered != null)
            return "FMM is recovering its library. Artwork refresh skipped.";
        var entry = library.Mods.SingleOrDefault(m => m.FileName.Equals(BaseFileName, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
            return $"Import {BaseFileName} once to enable artwork refresh.";
        string destination = library.PathOf(entry);

        if (ModPackageExporter.ReadGameBuild(game) != SupportedGameBuild)
            return "FMM artwork refresh skipped for this CFB 27 game build.";
        if (!safeToReplace())
            return "Close CFB 27 and other FMM windows, then open FMM again to refresh artwork.";

        string stateDirectory = Path.Combine(dataRoot, "FmmArtwork");
        Directory.CreateDirectory(stateDirectory);
        string statePath = Path.Combine(stateDirectory, "state.json");
        var previous = File.Exists(statePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(statePath)) : null;
        if (previous != null && !destination.Equals(previous.Path, StringComparison.OrdinalIgnoreCase))
            previous = null;
        string currentHash = Hash(destination);
        if (currentHash != BaseHash && currentHash != previous?.PackageSha && currentHash != previous?.PreviousSha)
            return "The library copy of Offline TeamBuilder was edited or replaced elsewhere. Artwork refresh skipped.";

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string host = FbaeRuntimePlugin.PrepareHost(local);
        string arguments = "--prepare-artwork " + HostArguments.Encode(pluginPath) + " --private-root " + HostArguments.Encode(dataRoot);
        using (var child = FbaeRuntimePlugin.StartHost(host, arguments))
        {
            try { await child.WaitForExitAsync(cancellationToken); }
            catch (OperationCanceledException) { if (!child.HasExited) child.Kill(); throw; }
            if (child.ExitCode != 0)
                throw new IOException("The artwork compiler failed. See ArtworkCache/prepare-result.json.");
        }

        string generated = Path.Combine(dataRoot, "ArtworkCache", "OfflineTeamBuilder.fbmod");
        string inputHash = Hash(generated);
        if (previous?.InputSha == inputHash && previous.PackageSha == currentHash &&
            previous.Branding == TeamBuilderBranding.Revision)
            return "TeamBuilder artwork is up to date.";

        string work = Path.Combine(Path.GetDirectoryName(destination), ".otb-" + Guid.NewGuid().ToString("N"));
        string input = work + ".fbmod.tmp";
        string output = work + ".mod.tmp";
        string pendingState = Path.Combine(stateDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var icon = TeamBuilderBranding.ReadIcon();
            TeamBuilderBranding.ApplyToFrosty(generated, input, icon);
            if (inputHash != Hash(generated))
                throw new IOException("The source artwork changed while it was being prepared.");
            var registry = new ConverterRegistry();
            var converterType = Assembly.LoadFrom(converterAssembly)
                .GetType("FootballEditor.FrostyConverter.FrostyModManagerPlugin", throwOnError: true);
            ((IModManagerPlugin)Activator.CreateInstance(converterType)).Register(registry);
            var profiles = KnownProfiles.CreateRegistry();
            var request = new GameSessionRequest(game, new GameId(GameId), new AssetIndexCache(AssetIndexCache.DefaultDirectory));
            var opened = await GameSession.OpenAsync(profiles, new GameInstallationDetector(profiles), request, null, cancellationToken);
            using var session = opened.Value;
            var ebx = EbxAccess.Load(session, TypeInfoStore.CreateDefault()).Value;
            var converted = await registry.Converter.ConvertAsync(session, ebx, input, output, null, cancellationToken);
            if (converted.Changes < 5 || converted.Skipped.Count != 0 || !string.IsNullOrEmpty(converted.Warning))
                throw new IOException("FMM did not convert every artwork entry.");
            using (var package = ModPackage.Open(output))
            {
                if (package.Info.Name != BaseTitle || package.Info.Author != PluginIdentity.Authors ||
                    package.Info.Game != GameId || package.Info.GameBuild != SupportedGameBuild ||
                    package.Info.Version != PluginIdentity.Version || package.Info.Icon == null ||
                    package.Entries.Count != converted.Changes)
                    throw new IOException("The converted artwork package failed its identity check.");
            }

            if (!safeToReplace() || currentHash != Hash(destination))
                throw new IOException("The game, manager, or installed mod changed during the refresh. Reopen FMM to retry.");
            string nextHash = Hash(output);
            File.WriteAllText(pendingState, JsonSerializer.Serialize(new State(inputHash, nextHash, currentHash,
                destination, TeamBuilderBranding.Revision)));
            File.Move(pendingState, statePath, overwrite: true);
            string backup = Path.Combine(library.BackupFolder, "OfflineTeamBuilder-before-artwork-refresh.mod");
            Directory.CreateDirectory(library.BackupFolder);
            File.Replace(output, destination, backup);
            return "Updated TeamBuilder artwork in the existing FMM library entry.";
        }
        finally
        {
            File.Delete(input);
            File.Delete(output);
            File.Delete(pendingState);
        }
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private sealed class ConverterRegistry : IModManagerPluginRegistry
    {
        internal IModFileConverter Converter { get; private set; }
        public void AddModFileConverter(IModFileConverter converter) => Converter = converter;
        public void AddModFileExporter(IModFileExporter exporter) { }
    }
}
