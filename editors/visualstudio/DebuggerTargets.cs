using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Newtonsoft.Json.Linq;

namespace Sunfleck.VisualStudio;

internal static class DebuggerTargets
{
    private static string? launch;
    private static readonly HashSet<int> Authorized = new();
    private static readonly int OwnerPid = ReadOwnerPid();
    private static DateTimeOffset nextCheck;
    private static bool updating;

    private static int ReadOwnerPid()
    {
        using var process = Process.GetCurrentProcess();
        return process.Id;
    }

    internal static async Task<JArray?> DiscoverAsync(string root, string? preferredLaunch)
    {
        await UpdateAsync(root);
        var result = await FleckLanguageClient.DebugAsync("sunfleck/debugTargets",
            new { launch = preferredLaunch ?? launch, roots = new[] { root } });
        return result?["targets"] as JArray;
    }

    internal static async Task UpdateAsync(string root)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (updating || DateTimeOffset.UtcNow < nextCheck)
        {
            return;
        }
        updating = true;
        nextCheck = DateTimeOffset.UtcNow.AddSeconds(1);
        try
        {
            await ReconcileAsync(root);
        }
        catch (Exception error) when (error is COMException or IOException or InvalidOperationException or
            StreamJsonRpc.ConnectionLostException or StreamJsonRpc.RemoteInvocationException or OperationCanceledException)
        {
            Trace.WriteLine(error.Message, "Sunfleck debug discovery");
        }
        finally
        {
            updating = false;
        }
    }

    private static async Task ReconcileAsync(string root)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        var dte = ServiceProvider.GlobalProvider.GetService(typeof(EnvDTE.DTE)) as EnvDTE.DTE;
        if (dte is null)
        {
            return;
        }
        var current = new Dictionary<int, string>();
        try
        {
            foreach (EnvDTE.Process target in dte.Debugger.DebuggedProcesses)
            {
                if (target.ProcessID > 0)
                {
                    current[target.ProcessID] = System.IO.Path.GetFileName(target.Name) ?? "Sunfleck";
                }
            }
        }
        catch (COMException)
        {
            return;
        }
        var solution = dte.Solution?.FullName;
        string scope = string.IsNullOrEmpty(solution) ? root : Path.GetDirectoryName(solution) ?? root;
        if (current.Count != 0)
        {
            launch ??= Guid.NewGuid().ToString("N");
        }
        foreach (int pid in Authorized.Except(current.Keys).ToArray())
        {
            await FleckLanguageClient.DebugAsync("sunfleck/debugRevoke", new { launch, ownerPid = OwnerPid, pid });
            Authorized.Remove(pid);
        }
        foreach (var pair in current.Where(entry => !Authorized.Contains(entry.Key)))
        {
            var grant = await FleckLanguageClient.DebugAsync("sunfleck/debugAuthorize",
                new { launch, ownerPid = OwnerPid, root = scope, label = pair.Value, pid = pair.Key });
            if (grant?["launch"] is not null)
            {
                Authorized.Add(pair.Key);
            }
        }
        if (current.Count == 0)
        {
            launch = null;
        }
    }
}
