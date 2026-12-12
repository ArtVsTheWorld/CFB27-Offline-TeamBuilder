using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace OfflineTeamBuilderRuntime;

internal sealed class FmmModFolderUse : IDisposable
{
    private const int MoreData = 234;
    private readonly uint session;
    private readonly string modRoot;
    private readonly (DateTime Written, long Length)? buildStamp;

    private FmmModFolderUse(uint session, string modRoot, (DateTime, long)? buildStamp)
    {
        this.session = session;
        this.modRoot = modRoot;
        this.buildStamp = buildStamp;
    }

    internal static FmmModFolderUse Open(string executablePath, string modRoot)
    {
        string gameRoot = Path.GetDirectoryName(executablePath);
        string modData = Path.Combine(modRoot, "Data");
        string win32 = Path.Combine(modData, "Win32");
        if (!Directory.Exists(win32)) return null;

        var buildStamp = ReadBuildStamp(modRoot);
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };
        // FMM mirrors stock archives at their original paths and writes new CAS files
        // into free slots. A vanilla game can hold the mirrored files via hard links.
        string[] generated = Directory.EnumerateFiles(win32, "cas_*.cas", options)
            .Where(file =>
            {
                string relative = Path.GetRelativePath(modData, file);
                return !File.Exists(Path.Combine(gameRoot, "Data", relative)) &&
                    !File.Exists(Path.Combine(gameRoot, "Patch", relative));
            })
            .ToArray();
        if (generated.Length == 0) return null;
        if (buildStamp != ReadBuildStamp(modRoot))
            throw new IOException("The FMM mod folder was rebuilt while checking launch files.");

        Check(RmStartSession(out uint session, 0, new StringBuilder(33)), "start session");
        try
        {
            Check(RmRegisterResources(session, (uint)generated.Length, generated, 0, IntPtr.Zero, 0, IntPtr.Zero),
                "register generated CAS files");
            return new FmmModFolderUse(session, modRoot, buildStamp);
        }
        catch
        {
            RmEndSession(session);
            throw;
        }
    }

    internal bool IsCurrentBuild() => Directory.Exists(modRoot) && buildStamp == ReadBuildStamp(modRoot);

    private static (DateTime Written, long Length)? ReadBuildStamp(string root)
    {
        var stamp = new FileInfo(Path.Combine(root, "mod-manager-build.txt"));
        return stamp.Exists ? (stamp.LastWriteTimeUtc, stamp.Length) : null;
    }

    internal HashSet<(int Pid, long StartTicks)> GetUsingProcesses()
    {
        var users = Array.Empty<ProcessInfo>();
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            uint count = (uint)users.Length;
            int result = RmGetList(session, out uint needed, ref count, users, out _);
            if (result == MoreData)
            {
                users = new ProcessInfo[needed];
                continue;
            }
            Check(result, "list processes using the launch mod files");
            var owners = new HashSet<(int, long)>();
            for (int i = 0; i < count; ++i)
            {
                var user = users[i];
                long fileTime = ((long)user.StartHigh << 32) | user.StartLow;
                owners.Add((user.Pid, DateTime.FromFileTimeUtc(fileTime).Ticks));
            }
            return owners;
        }
        // Retry on the next poll if processes were opening or closing files during the query.
        return new HashSet<(int, long)>();
    }

    public void Dispose() => RmEndSession(session);

    private static void Check(int error, string operation)
    {
        if (error != 0)
            throw new Win32Exception(error, $"Windows Restart Manager could not {operation} (error {error}).");
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        internal int Pid;
        internal uint StartLow;
        internal uint StartHigh;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        internal string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        internal string ServiceName;
        internal uint AppType;
        internal uint AppStatus;
        internal uint SessionId;
        [MarshalAs(UnmanagedType.Bool)]
        internal bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint fileCount, string[] files,
        uint processCount, IntPtr processes, uint serviceCount, IntPtr services);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count,
        [In, Out] ProcessInfo[] apps, out uint rebootReasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
}
