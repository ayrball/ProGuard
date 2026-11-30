using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using ProGuard.Core.Native;

namespace ProGuard.Engine.IPC;

/// <summary>Who sent an IPC request, as far as <see cref="IpcAuthorization"/> needs to know.</summary>
public interface IIpcCaller
{
    /// <summary>Account name, for logs and error replies.</summary>
    string Name { get; }

    /// <summary>True for SYSTEM and for an elevated administrator; false for a UAC-filtered administrator token.</summary>
    bool IsAdministrator { get; }

    /// <summary>
    /// The caller's account SID, recorded as the author of the rules and profiles it saves. Null when unknown; a
    /// standard user's rule then matches no process (see <see cref="ProGuard.Core.Models.RuleAuthorship"/>).
    /// </summary>
    string? Sid => null;

    /// <summary>Whether the caller's own token could open process <paramref name="pid"/> with <paramref name="access"/>.</summary>
    bool CanOpenProcess(int pid, ProcessAccessFlags access);

    /// <summary>
    /// The ids among <paramref name="processes"/> that the caller's own token could open with <paramref name="access"/>.
    /// Each process is named by id and start time, so an answer about a process is never applied to a different one
    /// that took over its id. The default asks <see cref="CanOpenProcess"/> one by one; a pipe caller overrides it to
    /// impersonate the client once for the whole list and to remember the answers for the life of the connection.
    /// </summary>
    IReadOnlySet<int> FilterOpenable(IReadOnlyList<(int Pid, DateTime StartTimeUtc)> processes, ProcessAccessFlags access)
    {
        var openable = new HashSet<int>();
        foreach (var (pid, _) in processes)
            if (CanOpenProcess(pid, access)) openable.Add(pid);
        return openable;
    }
}

public static class IpcCaller
{
    /// <summary>Code running inside the engine, which already has the engine's rights.</summary>
    public static IIpcCaller InProcess { get; } = new InProcessCaller();

    private sealed class InProcessCaller : IIpcCaller
    {
        public string Name => "engine";
        public bool IsAdministrator => true;
        public bool CanOpenProcess(int pid, ProcessAccessFlags access) => true;

        public IReadOnlySet<int> FilterOpenable(IReadOnlyList<(int Pid, DateTime StartTimeUtc)> processes, ProcessAccessFlags access) =>
            processes.Select(p => p.Pid).ToHashSet();
    }
}

/// <summary>
/// The account at the other end of a command-pipe connection. Every check impersonates the client, so Windows applies
/// the client's own token, including its integrity level and the absence of SeDebugPrivilege, rather than the
/// engine's SYSTEM token.
/// </summary>
internal sealed class PipeCaller : IIpcCaller
{
    private readonly NamedPipeServerStream _pipe;

    // What FilterOpenable learned about each (process, start time, access), so a UI polling every second doesn't
    // repeat the same few hundred checks. Rebuilt from each call's own list, so it never outgrows the process list.
    private readonly object _cacheLock = new();
    private Dictionary<(int Pid, long StartTicks, ProcessAccessFlags Access), bool> _openable = new();

    private PipeCaller(NamedPipeServerStream pipe, string name, string? sid, bool isAdministrator)
    {
        _pipe = pipe;
        Name = name;
        Sid = sid;
        IsAdministrator = isAdministrator;
    }

    public string Name { get; }
    public string? Sid { get; }
    public bool IsAdministrator { get; }

    /// <summary>
    /// Reads the client's identity from its token. Windows lets a server impersonate only after it has read from the
    /// pipe, so call this after the first request arrives. Returns null when the client can't be identified (for
    /// example, it connected anonymously).
    /// </summary>
    public static PipeCaller? Identify(NamedPipeServerStream pipe)
    {
        string? name = null;
        string? sid = null;
        var isAdministrator = false;
        try
        {
            RunAsClient(pipe, () =>
            {
                using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                name = identity.Name;
                sid = identity.User?.Value;
                isAdministrator = identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            });
        }
        catch (Exception)
        {
            return null;
        }
        return name == null ? null : new PipeCaller(pipe, name, sid, isAdministrator);
    }

    public IReadOnlySet<int> FilterOpenable(IReadOnlyList<(int Pid, DateTime StartTimeUtc)> processes, ProcessAccessFlags access)
    {
        lock (_cacheLock)
        {
            var answers = new Dictionary<(int, long, ProcessAccessFlags), bool>(processes.Count);
            var unknown = new List<(int Pid, long StartTicks)>();
            foreach (var (pid, start) in processes)
            {
                var key = (pid, start.Ticks, access);
                if (_openable.TryGetValue(key, out var known)) answers[key] = known;
                else if (!answers.ContainsKey(key)) unknown.Add((pid, start.Ticks));
            }

            if (unknown.Count > 0)
            {
                // One impersonation for every check: it costs far more than the OpenProcess calls inside it. Through
                // RunAsClient below, never _pipe.RunAsClient directly: this runs on every snapshot request, and the
                // client's identity must not reach the connection's ExecutionContext and later engine work.
                var results = new bool[unknown.Count];
                var ran = false;
                try
                {
                    RunAsClient(_pipe, () =>
                    {
                        ran = true;
                        for (var i = 0; i < unknown.Count; i++)
                        {
                            var handle = Kernel32.OpenProcess(access, false, unknown[i].Pid);
                            if (handle == IntPtr.Zero) continue;
                            results[i] = true;
                            Kernel32.CloseHandle(handle);
                        }
                    });
                }
                catch (Exception)
                {
                    // The client went away or can't be impersonated: refuse, and don't remember the refusal.
                    if (!ran) return new HashSet<int>(processes.Where(p => answers.TryGetValue((p.Pid, p.StartTimeUtc.Ticks, access), out var ok) && ok).Select(p => p.Pid));
                }
                for (var i = 0; i < unknown.Count; i++)
                    answers[(unknown[i].Pid, unknown[i].StartTicks, access)] = results[i];
            }

            _openable = answers;
            return new HashSet<int>(processes.Where(p => answers[(p.Pid, p.StartTimeUtc.Ticks, access)]).Select(p => p.Pid));
        }
    }

    public bool CanOpenProcess(int pid, ProcessAccessFlags access)
    {
        var allowed = false;
        try
        {
            RunAsClient(_pipe, () =>
            {
                var handle = Kernel32.OpenProcess(access, false, pid);
                if (handle == IntPtr.Zero) return;
                allowed = true;
                Kernel32.CloseHandle(handle);
            });
        }
        catch (Exception)
        {
            return false;
        }
        return allowed;
    }

    /// <summary>
    /// Runs <paramref name="action"/> as the client, and keeps the client's identity inside this call.
    /// <para>
    /// <see cref="NamedPipeServerStream.RunAsClient"/> alone is not enough. It sets the thread's token directly, and
    /// <see cref="WindowsIdentity"/> code that runs while a thread is impersonating that way (reading
    /// <see cref="WindowsIdentity.Name"/> calls <see cref="WindowsIdentity.RunImpersonated"/>) stores the client's token
    /// in the current ExecutionContext. From then on every await continuation, task and timer of that flow runs as the
    /// client: on the installed service "Purge now" failed to open SYSTEM's own token, and Memory Trim timers set up over
    /// IPC ran as the user. Running the delegate through Task.Run with the flow suppressed did not confine it: the caller
    /// blocks on that task from a thread pool thread, and the pool then often runs ("inlines") the task on the caller's
    /// own thread, in the caller's own context.
    /// </para>
    /// <para>
    /// So the raw impersonation now does nothing but copy the client's token, and the work runs through
    /// <see cref="WindowsIdentity.RunImpersonated"/>, which does its own context changes inside ExecutionContext.Run and
    /// undoes them on the way out, on whatever thread it runs. <paramref name="action"/> must stay synchronous and
    /// queue no work: a task or timer it started would carry the client's identity. (Suppressing the flow inside it
    /// is no way out: <see cref="WindowsIdentity.Name"/> then throws, as it needs to capture the context.) For the same
    /// reason, never call this with the flow suppressed: RunImpersonated throws, and the caller is refused. Throws when
    /// the client can't be impersonated.
    /// </para>
    /// </summary>
    private static void RunAsClient(NamedPipeServerStream pipe, Action action)
    {
        using var token = OpenClientToken(pipe);
        WindowsIdentity.RunImpersonated(token, action);
    }

    /// <summary>
    /// A copy of the client's token. Only this P/Invoke runs while the thread impersonates the client directly, so no
    /// managed code gets the chance to store the client's identity anywhere.
    /// </summary>
    private static SafeAccessTokenHandle OpenClientToken(NamedPipeServerStream pipe)
    {
        SafeAccessTokenHandle? token = null;
        var error = 0;
        pipe.RunAsClient(() =>
        {
            // OpenAsSelf: the engine's own token, not the client's, decides whether the thread token may be opened.
            if (!OpenThreadToken(GetCurrentThread(), TokenAccessLevels.Query | TokenAccessLevels.Duplicate | TokenAccessLevels.Impersonate, true, out token))
                error = Marshal.GetLastPInvokeError();
        });
        if (token == null || token.IsInvalid)
        {
            token?.Dispose();
            throw new Win32Exception(error, "Could not read the pipe client's token");
        }
        return token;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenThreadToken(IntPtr thread, TokenAccessLevels desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool openAsSelf, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
}
