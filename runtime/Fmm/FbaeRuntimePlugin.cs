using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FootballEditor.Plugins;

namespace OfflineTeamBuilderRuntime;

public sealed class FbaeRuntimePlugin : IModManagerPlugin, IModManagerGameLaunchPlugin
{
    private const string GameId = "cfb27";
    private const string GameExe = "CollegeFB27.exe";
    private const string HostExe = "OfflineTeamBuilder.Host.exe";
    private const string HostHash = "2e2942d6974b07986373cdcc27a3251553287a5fd7bb81b4e56f464a3f6e0f7a";
    private LaunchRequest pendingLaunch;
    private int launchGeneration;

    private sealed record LaunchRequest(string ExecutablePath, string ModRoot, DateTime StartUtc, int Generation);

    public void Register(IModManagerPluginRegistry registry)
    {
        FmmArtworkRefresh.OnManagerStartup();
        FmmSharedUiRefresh.OnManagerStartup();
    }

    internal static bool ShouldLaunch(ModManagerGameLaunchPhase stage, ModManagerGameLaunchContext context) =>
        stage == ModManagerGameLaunchPhase.Started && context.WithMods && context.ProcessId > 0 &&
        string.Equals(context.GameId, GameId, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(context.ExecutablePath), GameExe, StringComparison.OrdinalIgnoreCase);

    public void OnGameLaunchEvent(ModManagerGameLaunchPhase stage, ModManagerGameLaunchContext context)
    {
        if (stage == ModManagerGameLaunchPhase.BeforeLaunch)
        {
            int generation = Interlocked.Increment(ref launchGeneration);
            pendingLaunch = context.WithMods && !string.IsNullOrWhiteSpace(context.ModRoot) &&
                string.Equals(context.GameId, GameId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetFileName(context.ExecutablePath), GameExe, StringComparison.OrdinalIgnoreCase)
                ? new LaunchRequest(Path.GetFullPath(context.ExecutablePath), Path.GetFullPath(context.ModRoot),
                    DateTime.UtcNow, generation)
                : null;
            return;
        }

        if (!ShouldLaunch(stage, context)) return;
        LaunchRequest launch = Interlocked.Exchange(ref pendingLaunch, null);
        if (launch == null || !string.Equals(launch.ExecutablePath, Path.GetFullPath(context.ExecutablePath), StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(launch.ModRoot, context.ModRoot == null ? null : Path.GetFullPath(context.ModRoot), StringComparison.OrdinalIgnoreCase))
            return;

        int starterPid = context.ProcessId.Value;
        _ = Task.Run(async () =>
        {
            LogLaunch($"FMM_STARTED starterPid={starterPid}");
            try
            {
                await TrackLaunch(launch.ExecutablePath, launch.StartUtc, starterPid, TimeSpan.FromSeconds(30),
                    () => Volatile.Read(ref launchGeneration) == launch.Generation, StartGameHost, LogLaunch);
            }
            catch (Exception error)
            {
                LogLaunch($"FMM_TRACK_FAILED starterPid={starterPid}: {error.Message}");
            }
        });
    }

    internal static async Task TrackLaunch(string executablePath, DateTime startUtc, int starterPid, TimeSpan timeout,
        Func<bool> isCurrentLaunch, Action<int, long> startHost, Action<string> log)
    {
        // EA can replace the first process with a new instance of the same game executable.
        var attempted = new HashSet<(int Pid, long StartTicks)>();
        var watch = Stopwatch.StartNew();
        string processName = Path.GetFileNameWithoutExtension(executablePath);
        Process attached = null;
        try
        {
            while (isCurrentLaunch() && watch.Elapsed < timeout)
            {
                if (attached != null && attached.HasExited)
                {
                    log($"FMM_GAME_EXITED pid={attached.Id}; looking for a replacement");
                    attached.Dispose();
                    attached = null;
                }

                if (attached == null)
                {
                    foreach (Process candidate in Process.GetProcessesByName(processName))
                    {
                        try
                        {
                            if (attached != null || candidate.HasExited) continue;
                            DateTime createdUtc = candidate.StartTime.ToUniversalTime();
                            if (createdUtc < startUtc ||
                                !string.Equals(candidate.MainModule?.FileName, executablePath, StringComparison.OrdinalIgnoreCase) ||
                                !attempted.Add((candidate.Id, createdUtc.Ticks)) || !isCurrentLaunch()) continue;
                            try
                            {
                                startHost(candidate.Id, createdUtc.Ticks);
                                attached = candidate;
                                log($"FMM_HOST_DISPATCHED gamePid={candidate.Id} starterPid={starterPid}");
                            }
                            catch (Exception error)
                            {
                                log($"FMM_HOST_FAILED gamePid={candidate.Id}: {error.Message}");
                            }
                        }
                        catch (InvalidOperationException) { /* Process exited during inspection. */ }
                        catch (Win32Exception) { /* Its image path is temporarily unavailable. */ }
                        finally
                        {
                            if (candidate != attached) candidate.Dispose();
                        }
                    }
                }

                await Task.Delay(200).ConfigureAwait(false);
            }

            if (isCurrentLaunch() && attached == null)
                log($"FMM_TRACK_TIMEOUT starterPid={starterPid}; no matching game process remained");
        }
        finally { attached?.Dispose(); }
    }

    private static void StartGameHost(int gamePid, long startTicks)
    {
        var arguments = new HostArguments
        {
            GamePid = gamePid,
            GameStart = startTicks,
            PluginPath = typeof(FbaeRuntimePlugin).Assembly.Location,
            ManagerPath = Environment.ProcessPath,
            ManagerPid = Environment.ProcessId
        };
        string host = PrepareHost(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        using var process = StartHost(host, arguments.CommandLine());
        LogLaunch($"FMM_HELPER_STARTED hostPid={process.Id} gamePid={gamePid}");
    }

    private static void LogLaunch(string message)
    {
        string line = $"{DateTime.UtcNow:O} {message}";
        Trace.WriteLine(line);
        string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ace", "OfflineTeamBuilder");
        try
        {
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "fmm-launch.log"), line + Environment.NewLine);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // Use the released payload and cache path shared with the MMC edition.
    // Atomic publication lets either manager create the same cache safely.
    internal static string PrepareHost(string localAppData)
    {
        string directory = Path.Combine(localAppData, "Ace", "OfflineTeamBuilder", "Host", PluginIdentity.Version, HostHash);
        Directory.CreateDirectory(directory);
        string host = Path.Combine(directory, HostExe);
        if (!File.Exists(host))
        {
            string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (Stream resource = typeof(FbaeRuntimePlugin).Assembly.GetManifestResourceStream(HostExe)
                    ?? throw new InvalidDataException("The released TeamBuilder helper is missing."))
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                    resource.CopyTo(file);
                VerifyPayload(temporary);
                try { File.Move(temporary, host); }
                catch (IOException) when (File.Exists(host)) { }
            }
            finally { File.Delete(temporary); }
        }
        VerifyPayload(host);
        return host;
    }

    private static void VerifyPayload(string path)
    {
        using var file = File.OpenRead(path);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(file)), HostHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The TeamBuilder helper failed its {PluginIdentity.Version} integrity check.");
    }

    internal static Process StartHost(string path, string arguments) =>
        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            Arguments = arguments,
            WorkingDirectory = Path.GetDirectoryName(path),
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        }) ?? throw new InvalidOperationException("Could not start the TeamBuilder helper.");
}
