using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FootballEditor.Services;
using FootballEditor.Services.Mods;
using FootballEditor.Services.Mods.Packages;
using Frostbite.Core;

namespace OfflineTeamBuilderRuntime;

internal static class FmmSharedUiBuilder
{
    internal static readonly string[] Menus =
    {
        "common/ui/node_cfm/hub/corenode.ast",
        "common/ui/node_cfm/newcareer/corenode.ast",
        "common/ui/madden/ultimatecareer/screen/newcareer/customizehub.ast"
    };
    private const string Normal = "ContentShared/global/RtamStorages/Presentation_Common";
    private const string Frontend = "UISharedData/global/RtamStorages/UIPreload/uipreload_frontend";
    private const string Ucm = "UISharedData/global/RtamStorages/UIPreload/uipreload_ucm";
    private const string WorkPrefix = "otb-shared-ui-";

    internal static async Task<string[]> BuildAsync(GameSession session, EbxAccess ebx, ModPackage teamBuilder,
        IReadOnlyList<ModPackage> active, string output, ModPackageInfo info, CancellationToken token)
    {
        long gameBuild = FmmArtworkRefresh.SupportedGameBuild;
        var others = active.Where(mod => mod != teamBuilder).ToArray();
        // Start with the highest-priority other mod editing each menu. Put
        // TeamBuilder last for the lookup so its stock edits cannot mask donors.
        var order = ModLoadOrder.Analyze(session.GameDatabase, others.Append(teamBuilder).ToArray(), true, gameBuild);
        var contested = order.Contested
            .Where(row => Menus.Contains(row.Asset, StringComparer.OrdinalIgnoreCase) && !row.AllLoad &&
                row.Mods.Any(mod => mod.Mod == teamBuilder) && row.Winner != teamBuilder)
            .ToDictionary(row => row.Asset, row => row.Winner, StringComparer.OrdinalIgnoreCase);
        if (contested.Count == 0) return Array.Empty<string>();

        var donors = others.Where(contested.Values.Contains).ToArray();
        var donorOrder = ModLoadOrder.Analyze(session.GameDatabase, donors, true, gameBuild);
        var merged = await ModMerger.CreateChangesAsync(session, ebx, donorOrder, null, token);
        string[] menuWarnings = merged.Warnings.Where(w => contested.Keys.Any(asset =>
            w.Contains(asset, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (menuWarnings.Length != 0)
            throw new InvalidDataException("FMM reported errors resolving the menu donors: " +
                string.Join(" | ", menuWarnings.Take(3)));

        var collectors = (await LegacyFileImporter.ReadAllCollectorsAsync(session, ebx, token))
            .Where(c => new[] { Normal, Frontend, Ucm }.Contains(c.Asset.Name, StringComparer.OrdinalIgnoreCase))
            .ToDictionary(c => c.Asset.Name, StringComparer.OrdinalIgnoreCase);
        var changes = merged.Changes.OfType<ChunkChange>().ToLookup(change => change.Id);
        var inputs = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        var stock = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (string asset in contested.Keys)
        {
            string preload = asset == Menus[2] ? Ucm : Frontend;
            byte[] normal = await ReadWinner(session, collectors[Normal], changes, asset, token);
            byte[] preloaded = await ReadWinner(session, collectors[preload], changes, asset, token);
            if (!normal.AsSpan().SequenceEqual(preloaded))
                throw new InvalidDataException($"Normal and preload versions differ for {asset}.");
            inputs.Add(asset, normal);
            if (asset != Menus[0])
            {
                var files = await LegacyFileImporter.GameFilesAsync(session, collectors[Normal], new[] { asset }, token);
                stock.Add(asset, files[asset]);
            }
        }

        var patched = await PatchAsync(inputs, stock, token);
        if (patched.Count == 0) return Array.Empty<string>();
        // FMM may choose a generated collector's manifest and payload chunks over
        // lower-priority entries. Include the effective pack's existing files in
        // that collector so the menu overlay cannot restore them to stock.
        var packOrder = ModLoadOrder.Analyze(session.GameDatabase, active, true, gameBuild);
        var pack = await ModMerger.CreateChangesAsync(session, ebx, packOrder, null, token);
        var packChanges = pack.Changes.OfType<ChunkChange>().ToLookup(change => change.Id);
        var project = ModProject.CreateNew(new GameId(FmmArtworkRefresh.GameId));
        foreach (var collector in collectors.Values)
        {
            var replacements = patched.Where(pair => collector.Manifest.Files.Any(file =>
                file.Name.Equals(pair.Key, StringComparison.OrdinalIgnoreCase)))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            if (replacements.Count == 0) continue;
            var collectorChunks = collector.Manifest.Files.Select(file => file.ChunkId)
                .Append(collector.ManifestChunk).Distinct();
            var existing = new ModEntry(collector.EntryName, ModEntryKind.LegacyFiles, collector.Asset.Name,
                collector.Asset.Sha1, collectorChunks.SelectMany(id => packChanges[id]).Cast<ModChange>().ToArray(),
                DateTimeOffset.UtcNow);
            var expected = (await LegacyFileImporter.ReplacedFilesAsync(session, collector, existing, token))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            foreach (var pair in replacements)
                expected[pair.Key] = pair.Value;

            var entry = await LegacyFileImporter.ImportAsync(session, collector, existing, replacements, token);
            if (entry == null)
                throw new InvalidDataException($"The patched menus did not produce a replacement in {collector.Asset.Name}.");
            var verified = await LegacyFileImporter.ReplacedFilesAsync(session, collector, entry, token);
            if (verified.Count != expected.Count || expected.Any(pair =>
                !verified.TryGetValue(pair.Key, out byte[] actual) || !actual.AsSpan().SequenceEqual(pair.Value)))
                throw new InvalidDataException($"FMM did not preserve the resolved files in {collector.Asset.Name}.");
            project.Set(entry);
        }
        await ModPackageExporter.ExportAsync(session, ebx, project, info, output, null, token);
        using var final = ModPackage.Open(output);
        if (final.Info.Name != info.Name || final.Info.Author != info.Author || final.Info.GameBuild != gameBuild ||
            final.Info.Version != info.Version || final.Info.Icon == null || !final.Info.Icon.AsSpan().SequenceEqual(info.Icon) ||
            final.Entries.Count != project.Entries.Count)
            throw new InvalidDataException("The Shared UI export failed package verification.");

        return patched.Keys.Select(asset => $"{asset} <- {contested[asset].Info.Name} {contested[asset].Info.Version}").ToArray();
    }

    private static async Task<byte[]> ReadWinner(GameSession session, LegacyCollector collector,
        ILookup<ChunkId, ChunkChange> changes, string asset, CancellationToken token)
    {
        var file = collector.Manifest.Files.Single(entry => entry.Name.Equals(asset, StringComparison.OrdinalIgnoreCase));
        var relevant = changes[collector.ManifestChunk].Concat(changes[file.ChunkId]).Distinct().Cast<ModChange>().ToArray();
        var entry = new ModEntry(collector.EntryName, ModEntryKind.LegacyFiles, asset, collector.Asset.Sha1,
            relevant, DateTimeOffset.UtcNow);
        var replacements = await LegacyFileImporter.ReplacedFilesAsync(session, collector, entry, token);
        if (!replacements.TryGetValue(asset, out byte[] bytes))
            throw new InvalidDataException($"The winning mod did not supply {asset} in {collector.Asset.Name}.");
        return bytes;
    }

    private static async Task<Dictionary<string, byte[]>> PatchAsync(
        Dictionary<string, byte[]> inputs, Dictionary<string, byte[]> stock, CancellationToken token)
    {
        string temp = Path.GetFullPath(Path.GetTempPath());
        string work = Path.Combine(temp, WorkPrefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var assembly = typeof(FmmSharedUiBuilder).Assembly;
            using (var zip = new ZipArchive(assembly.GetManifestResourceStream("OfflineTeamBuilder.SharedUiWorker.zip")))
                zip.ExtractToDirectory(work);
            string builder = Path.Combine(work, "Builder");
            string script = Path.Combine(builder, "Tools", "fmm_patch.py");
            using (var file = File.Create(script))
            using (var source = assembly.GetManifestResourceStream("OfflineTeamBuilder.SharedUiPatch.py"))
                source.CopyTo(file);
            foreach (var pair in inputs)
                Write(Path.Combine(builder, "Inputs", "Winner", pair.Key), pair.Value);
            foreach (var pair in stock)
                Write(Path.Combine(builder, "Inputs", "Stock", Normal, pair.Key), pair.Value);
            var start = new ProcessStartInfo(Path.Combine(work, "Python", "python.exe"))
            {
                WorkingDirectory = builder,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add(script);
            using var process = Process.Start(start) ?? throw new IOException("Could not start the Shared UI worker.");
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException) { if (!process.HasExited) process.Kill(); throw; }
            if (process.ExitCode != 0)
                throw new InvalidDataException("Menu patch rejected: " + (await stderr).Trim());
            await stdout;
            var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in inputs)
            {
                byte[] patched = File.ReadAllBytes(Path.Combine(builder, "Output", pair.Key));
                if (!patched.AsSpan().SequenceEqual(pair.Value)) result.Add(pair.Key, patched);
            }
            return result;
        }
        finally
        {
            if (string.Equals(Path.GetDirectoryName(Path.GetFullPath(work)),
                Path.TrimEndingDirectorySeparator(temp), StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(work).StartsWith(WorkPrefix, StringComparison.Ordinal))
                Directory.Delete(work, recursive: true);
        }
    }

    private static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, bytes);
    }
}
