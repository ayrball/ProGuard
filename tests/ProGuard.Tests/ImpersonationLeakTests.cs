using System;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using ProGuard.Core.Native;
using ProGuard.Engine.IPC;

namespace ProGuard.Tests;

/// <summary>
/// The engine checks each request by impersonating the pipe client. Whatever it does afterwards (later requests,
/// timers a request creates, await continuations) must run as the engine again: on the installed service a leaked
/// client identity made "Purge now" fail to open SYSTEM's token and Memory Trim timers set up over IPC run as the user.
/// <para>
/// Here the test runner is both server and client, as the same user and not as a service. The leak still shows: the
/// thread pool reports the client's impersonation token (level Impersonation) where the engine's own token has none.
/// It shows only when the check runs on a thread pool thread, as the engine's connection handler does. Before xUnit 2.9
/// the two tests below ran on xUnit's own threads and passed with the leak in place, so
/// <see cref="IdentifyingTheCallerOnAPoolThread_LeavesNoClientIdentityInItsContext"/> puts itself on the pool.
/// </para>
/// </summary>
public class ImpersonationLeakTests
{
    private static TokenImpersonationLevel CurrentLevel()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        return identity.ImpersonationLevel;
    }

    [Fact]
    public Task CheckingTheCaller_LeavesNoClientIdentityBehind() =>
        AssertNoLeakAfter(caller => Assert.True(caller.CanOpenProcess(Environment.ProcessId, ProcessAccessFlags.QueryLimitedInformation)));

    /// <summary>The snapshot's per-caller path filter impersonates on every request from a standard user.</summary>
    [Fact]
    public Task FilteringTheSnapshotForTheCaller_LeavesNoClientIdentityBehind() =>
        AssertNoLeakAfter(caller =>
        {
            var self = (Environment.ProcessId, System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime());
            Assert.Contains(Environment.ProcessId, caller.FilterOpenable(new[] { self }, ProcessAccessFlags.QueryLimitedInformation));
        });

    /// <summary>
    /// The engine identifies and checks each client on a thread pool thread. Every check must leave that thread's
    /// ExecutionContext without the client's identity, whichever thread the check itself ran on. The leak this guards
    /// against showed only when the pool ran the check on the caller's own thread, which it does often but not always,
    /// so the test repeats. It reads the context on a new thread through ExecutionContext.Run, so the answer doesn't
    /// depend on which pool thread runs later work.
    /// </summary>
    [Fact]
    public async Task IdentifyingTheCallerOnAPoolThread_LeavesNoClientIdentityInItsContext()
    {
        for (var i = 0; i < 50; i++)
        {
            var (onThread, inContext) = await Task.Run(CheckTheCallerAndReadTheContext);
            Assert.Equal(TokenImpersonationLevel.None, onThread);
            Assert.Equal(TokenImpersonationLevel.None, inContext);
        }
    }

    private static (TokenImpersonationLevel OnThread, TokenImpersonationLevel InContext) CheckTheCallerAndReadTheContext()
    {
        Assert.True(Thread.CurrentThread.IsThreadPoolThread);
        var name = "ProGuardTest_" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var release = new ManualResetEventSlim();
        // The client gets its own thread, so it never takes a pool thread the check could otherwise run on.
        var client = new Thread(() =>
        {
            try
            {
                using var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Impersonation);
                c.Connect(5000);
                new StreamWriter(c) { AutoFlush = true }.WriteLine("hello");
                release.Wait(10000);
            }
            catch (Exception) { } // the server side then times out and fails the test
        });
        client.Start();
        try
        {
            using (var timeout = new CancellationTokenSource(10000))
                server.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            new StreamReader(server).ReadLine();

            var caller = PipeCaller.Identify(server);
            Assert.NotNull(caller);
            Assert.True(caller!.CanOpenProcess(Environment.ProcessId, ProcessAccessFlags.QueryLimitedInformation));
            var self = (Environment.ProcessId, System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime());
            Assert.Contains(Environment.ProcessId, caller.FilterOpenable(new[] { self }, ProcessAccessFlags.QueryLimitedInformation));

            var onThread = CurrentLevel();
            var context = ExecutionContext.Capture()!;
            var inContext = TokenImpersonationLevel.Anonymous;
            var reader = new Thread(() => ExecutionContext.Run(context, _ => inContext = CurrentLevel(), null));
            reader.UnsafeStart(); // the thread starts in no context; only ExecutionContext.Run gives it this one
            reader.Join();
            return (onThread, inContext);
        }
        finally
        {
            release.Set();
            client.Join();
        }
    }

    private static async Task AssertNoLeakAfter(Action<PipeCaller> check)
    {
        var name = "ProGuardTest_" + Guid.NewGuid().ToString("N");
        using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        using var release = new ManualResetEventSlim();
        var client = Task.Run(() =>
        {
            using var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Impersonation);
            c.Connect(5000);
            new StreamWriter(c) { AutoFlush = true }.WriteLine("hello");
            release.Wait(10000);
        });
        try
        {
            await server.WaitForConnectionAsync();
            await new StreamReader(server).ReadLineAsync();
            Assert.Equal(TokenImpersonationLevel.None, CurrentLevel());

            var caller = PipeCaller.Identify(server);
            Assert.NotNull(caller);
            check(caller!);

            Assert.Equal(TokenImpersonationLevel.None, CurrentLevel());
            Assert.Equal(TokenImpersonationLevel.None, await Task.Run(CurrentLevel));
            var fromTimer = new TaskCompletionSource<TokenImpersonationLevel>();
            using (new Timer(_ => fromTimer.TrySetResult(CurrentLevel()), null, 50, Timeout.Infinite))
                Assert.Equal(TokenImpersonationLevel.None, await fromTimer.Task);
            await Task.Yield();
            Assert.Equal(TokenImpersonationLevel.None, CurrentLevel());
        }
        finally
        {
            release.Set();
            await client;
        }
    }
}
