using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using MiniPty.Internal;
using MiniPty.Terminal;
using static MiniPty.Tests.PtyBaselineTests;

namespace MiniPty.Tests;

/// <summary>
/// <see cref="PtyStartInfo.ConPty"/> and <see cref="ConPtyLibrary"/>: sessions on the out-of-band ConPTY an application
/// supplies, <c>conpty.dll</c> plus <c>OpenConsole.exe</c>. The test project references the
/// <c>Microsoft.Windows.Console.ConPTY</c> package, and <c>buildTransitive\MiniPty.ConPty.targets</c> stages the host
/// beside the DLL in this test's output, as it does for a package consumer. Windows only; elsewhere the type refuses to
/// load and <see cref="PtySession.Clear"/> is a no-op.
/// </summary>
/// <remarks>
/// One at a time: the census tests tell the implementation by the console host processes this test process has, and
/// the timing tests compare the two implementations under the same load.
/// </remarks>
[NotInParallel]
public sealed class PtyConPtyTests
{
    // Set on this test executable to make it the VT probe child of ForwardsTheSequencesTheInBoxHostConsumes.
    private const string VtProbeChildVariable = "MINIPTY_TESTS_VT_PROBE_CHILD";
    private const string DeviceAttributesQuery = "\e[c";
    private const string CursorPositionQuery = "\e[6n";
    private const string ClearScreen = "\e[2J";
    private const string CursorHome = "\e[1;1H";
    private const string OutOfBandHost = "OpenConsole.exe";
    private const string InBoxHost = "conhost.exe";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Modes and queries that the in-box console host of the measured Windows builds consumes instead of forwarding to
    /// the frontend when the child leaves its console input in the default mode, as the probe child does, and the start
    /// of each as it reaches the frontend through the out-of-band host.
    /// </summary>
    private static readonly (string Name, string Sequence, string Needle)[] VtProbes =
    [
        ("mouse tracking 1000", "\e[?1000h", "\e[?1000h"),
        ("any-event mouse tracking 1003", "\e[?1003h", "\e[?1003h"),
        ("SGR mouse encoding 1006", "\e[?1006h", "\e[?1006h"),
        ("application cursor keys (DECCKM)", "\e[?1h", "\e[?1h"),
        ("OSC 11 background color query", "\e]11;?\e\\", "\e]11;?"),
        ("DECRQSS", "\eP$qm\e\\", "\eP$qm"),
        ("XTGETTCAP", "\eP+q544e\e\\", "\eP+q544e"),
    ];

    // ---------------------------------------------------------------- Loading

    [Test]
    public async Task LoadResolvesTheExportsAndFindsTheHost()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var library = Library();

        await Assert.That(Path.IsPathFullyQualified(library.Path)).IsTrue();
        await Assert.That(library.Path.EndsWith("conpty.dll", StringComparison.OrdinalIgnoreCase)).IsTrue();
        await Assert.That(library.FileVersion.Major).IsGreaterThanOrEqualTo(1);
        await Assert.That(library.HasConsoleHost).IsTrue().Because($"OpenConsole.exe is staged for {library.Path}");

        // A 64-bit DLL has the host of its own architecture beside it. The 32-bit one has none there: a 32-bit host on
        // 64-bit Windows starts no console program, so it takes the operating system's host from a subdirectory
        // (buildTransitive\MiniPty.ConPty.targets).
        var directory = Path.GetDirectoryName(library.Path)!;
        var expectedHost = Environment.Is64BitProcess
            ? Path.Combine(directory, OutOfBandHost)
            : Path.Combine(directory, OperatingSystemArchitecture(), OutOfBandHost);
        await Assert.That(library.ConsoleHostPath).IsEqualTo(expectedHost);
        await Assert.That(File.Exists(Path.Combine(directory, OutOfBandHost))).IsEqualTo(Environment.Is64BitProcess);

        // One instance per path, whatever the casing.
        await Assert.That(ReferenceEquals(ConPtyLibrary.Load(library.Path), library)).IsTrue();
        await Assert.That(ReferenceEquals(ConPtyLibrary.Load(library.Path.ToUpperInvariant()), library)).IsTrue();
    }

    [Test]
    public async Task LoadRejectsWhatItCannotUse()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // The platform guard above does not reach into the lambdas, which the analyzer reports.
#pragma warning disable CA1416
        // A bare name would be searched for along the loader's path and could bind a copy the operating system ships.
        Assert.Throws<ArgumentException>(() => ConPtyLibrary.Load("conpty.dll"));
        Assert.Throws<ArgumentException>(() => ConPtyLibrary.Load(""));
        Assert.Throws<FileNotFoundException>(() => ConPtyLibrary.Load(
            Path.Combine(Path.GetTempPath(), "minipty-conpty-" + Guid.NewGuid().ToString("N"), "conpty.dll")));
        // A DLL that is not an out-of-band ConPTY: kernel32 exports CreatePseudoConsole, but not the Conpty-prefixed set.
        Assert.Throws<EntryPointNotFoundException>(() => ConPtyLibrary.Load(Path.Combine(Environment.SystemDirectory, "kernel32.dll")));
#pragma warning restore CA1416
        await Task.CompletedTask;
    }

    [Test]
    public async Task LoadIsWindowsOnly()
    {
        if (OperatingSystem.IsWindows())
            return;

        // Calling the Windows-only method elsewhere is the point of this test.
#pragma warning disable CA1416
        Assert.Throws<PlatformNotSupportedException>(() => ConPtyLibrary.Load("/tmp/conpty.dll"));
#pragma warning restore CA1416
        await Assert.That(ConPtyLibrary.TryLoadFromApplicationDirectory()).IsNull();
    }

    // ---------------------------------------------------------------- Which host runs

    /// <summary>
    /// The process census is the only direct evidence of which implementation a session runs on: a session on the
    /// out-of-band ConPTY runs under an <c>OpenConsole.exe</c> child of this process, one on the in-box ConPTY under a
    /// <c>conhost.exe</c> child, and both go away with the session.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SessionRunsUnderTheHostOfItsImplementation(bool outOfBand)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var host = outOfBand ? OutOfBandHost : InBoxHost;
        var startInfo = outOfBand ? Shell() with { ConPty = Library() } : Shell();
        await AssertSessionRunsUnderAsync(startInfo, host);
    }

    /// <summary>
    /// <c>conpty.dll</c> with no <c>OpenConsole.exe</c> where it looks launches the in-box <c>conhost.exe</c> instead,
    /// without an error. <see cref="ConPtyLibrary.HasConsoleHost"/> reports that before the first spawn.
    /// </summary>
    [Test]
    public async Task WithoutItsHostTheLibraryReportsSoAndSessionsRunOnConhost()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var staged = Library();
        // A copy of the DLL alone, kept in the test output: once loaded, a module cannot be deleted, and it need not be.
        var directory = Path.Combine(AppContext.BaseDirectory, "conpty-without-host");
        Directory.CreateDirectory(directory);
        var copy = Path.Combine(directory, "conpty.dll");
        if (!File.Exists(copy))
            File.Copy(staged.Path, copy);

        var library = ConPtyLibrary.Load(copy);
        await Assert.That(library.HasConsoleHost).IsFalse();
        await Assert.That(library.ConsoleHostPath).IsNull();
        await Assert.That(library.FileVersion).IsEqualTo(staged.FileVersion);

        // A 32-bit process on 64-bit Windows has no conhost.exe of its own architecture to fall back to (SysWOW64 holds
        // none), and there the start fails instead.
        if (!Environment.Is64BitProcess && Environment.Is64BitOperatingSystem)
        {
            Assert.Throws<Win32Exception>(() => Pty.Start(Shell() with { ConPty = library }).Dispose());
            return;
        }

        await AssertSessionRunsUnderAsync(Shell() with { ConPty = library }, InBoxHost);
    }

    // ---------------------------------------------------------------- Inherited cursor

    /// <summary>
    /// <see cref="PtyStartInfo.InheritCursor"/> on the out-of-band host: it asks for the cursor position, continues
    /// from the answer, and does not clear, as the in-box host does ([PtyInheritCursorTests]).
    /// </summary>
    [Test]
    public async Task InheritCursorContinuesFromTheAnsweredPositionOnTheOutOfBandHost()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await using var session = Pty.Start(WindowsCommand("echo INHERIT_MARKER") with { ConPty = Library(), InheritCursor = true });
        using var cts = new CancellationTokenSource(Timeout);
        var output = new StringBuilder();
        var answered = false;
        await foreach (var chunk in session.ReadOutputAsync(cts.Token))
        {
            output.Append(Encoding.UTF8.GetString(chunk.Data.Span));
            if (answered || output.ToString().IndexOf(CursorPositionQuery, StringComparison.Ordinal) < 0)
                continue;

            answered = true;
            await session.WriteInputAsync("\e[5;1R"u8.ToArray(), cts.Token);
        }

        var status = await session.WaitForExitAsync().WaitAsync(Timeout);
        await Assert.That(status.ExitCode).IsEqualTo(0);
        var text = output.ToString();
        await Assert.That(text).Contains(CursorPositionQuery);
        await Assert.That(text).Contains("INHERIT_MARKER");
        await Assert.That(text).DoesNotContain(ClearScreen);
    }

    /// <summary>
    /// Unanswered, the out-of-band host gives up on its startup answers after one second and runs the child (1043 ms
    /// measured), where the in-box host holds the child's output with no timeout.
    /// </summary>
    [Test]
    public async Task UnansweredInheritCursorIsBoundedOnTheOutOfBandHost()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await using var session = Pty.Start(WindowsCommand("echo BOUNDED_MARKER") with { ConPty = Library(), InheritCursor = true });
        var result = await session.CompleteAsync().WaitAsync(Timeout);

        await Assert.That(result.ExitCode).IsEqualTo(0);
        var text = result.GetText().ToString();
        await Assert.That(text).Contains(CursorPositionQuery);
        await Assert.That(text).Contains("BOUNDED_MARKER");
    }

    // ---------------------------------------------------------------- Behavior of the out-of-band host

    /// <summary>
    /// The in-box console host of the measured Windows builds consumes mouse tracking modes, DECCKM, and terminal
    /// queries from a child whose console input is in the default mode (it forwards the mouse modes and DECCKM once the
    /// child enables VT input). The out-of-band host forwards them whatever the input mode.
    /// </summary>
    [Test]
    public async Task ForwardsTheSequencesTheInBoxHostConsumes()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await using var session = Pty.Start(VtProbeChild() with { ConPty = Library() });
        var result = await session.CompleteAsync().WaitAsync(Timeout);

        await Assert.That(result.ExitCode).IsEqualTo(0);
        var output = result.GetText().ToString();
        foreach (var (name, _, needle) in VtProbes)
        {
            await Assert.That(output.Contains(needle, StringComparison.Ordinal)).IsTrue()
                .Because($"{name} should reach the frontend; output was {Escape(output)}");
        }
    }

    /// <summary>
    /// The out-of-band host asks the frontend what terminal it is when the session starts. A terminal emulator answers
    /// that on its own; a consumer that only reads does not, and with the verified package version the host does not
    /// wait for the answer, where earlier versions waited three seconds per session.
    /// </summary>
    [Test]
    public async Task ReadOnlyCompletionDoesNotWaitForTheDeviceAttributesAnswer()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var stopwatch = Stopwatch.StartNew();
        await using var session = Pty.Start(WindowsCommand("echo DA1_MARKER") with { ConPty = Library() });
        var result = await session.CompleteAsync().WaitAsync(Timeout);
        stopwatch.Stop();

        await Assert.That(result.ExitCode).IsEqualTo(0);
        var output = result.GetText().ToString();
        await Assert.That(output).Contains("DA1_MARKER");
        await Assert.That(output).Contains(DeviceAttributesQuery);
        await Assert.That(stopwatch.ElapsedMilliseconds).IsLessThan(2500)
            .Because("the host must not wait for a device attributes answer that never comes");
    }

    // ---------------------------------------------------------------- Release of the server reference

    /// <summary>
    /// MiniPty releases its reference to the console server once the child is attached, so the host exits with its
    /// last client and the output pipe breaks: output ends on the pipe break, and the post-exit drain never has to
    /// close the pseudo-console. Always on the out-of-band ConPTY; on the in-box one where <c>kernel32.dll</c> exports
    /// <c>ReleasePseudoConsole</c> (Windows 11 24H2, build 26100, and later), and elsewhere every in-box session still
    /// ends on the drain's close.
    /// </summary>
    /// <remarks>
    /// Told by what ended output, not by how long it took. A timed version (median exit-to-end latency under half the
    /// 100 ms quiet interval) failed under CPU oversubscription: the continuations it timed were delayed by more than
    /// the interval itself, and the exit continuation often resumed after the end of output. Under the same load the
    /// drain's close, which stays as the bound, still won the race with a released host's exit in 1 of 25 in-box
    /// sessions, so a released implementation passes when any session ended on the pipe break, which a host that was
    /// not released never does: it keeps the pipe open until the close.
    /// </remarks>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OutputEndsOnThePipeBreakAfterExit(bool outOfBand)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var canRelease = outOfBand || InBoxExportsRelease();
        await Assert.That(WindowsInterop.CanReleasePseudoConsole).IsEqualTo(InBoxExportsRelease());

        const int sessions = 5;
        var closedByDrain = 0;
        for (var i = 0; i < sessions; i++)
        {
            await using var session = Pty.Start(WindowsCommand("echo hi") with { ConPty = outOfBand ? Library() : null });
            await ReadAllTextAsync(session).WaitAsync(Timeout);
            // Read before disposal, which closes the transport on its own.
            if (session.OutputPump.IsCloseRequested)
                closedByDrain++;
        }

        var because = $"{closedByDrain} of {sessions} sessions ended output only once the post-exit drain closed the pseudo-console";
        if (canRelease)
            await Assert.That(closedByDrain).IsLessThan(sessions).Because(because);
        else
            await Assert.That(closedByDrain).IsEqualTo(sessions).Because(because);
    }

    /// <summary>
    /// A released host exits as soon as its last client has, so it must still write the child's last output before
    /// it goes: a child that writes and exits at once loses nothing, session after session.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task OutputWrittenJustBeforeExitArrivesAfterTheRelease(bool outOfBand)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var library = outOfBand ? Library() : null;
        for (var i = 0; i < 20; i++)
        {
            await using var session = Pty.Start(WindowsCommand($"echo LAST_OUTPUT_{i}") with { ConPty = library });
            var text = await ReadAllTextAsync(session).WaitAsync(Timeout);
            await Assert.That(text).Contains($"LAST_OUTPUT_{i}")
                .Because($"session {i} ended its output without the child's last line: {Escape(text)} " +
                    $"(close requested: {session.OutputPump.IsCloseRequested}, end forced: {session.OutputPump.IsEndOfOutputForced})");
        }
    }

    /// <summary>
    /// The release leaves the signal pipe in place, so a resize after it still reaches the child. The child blocks on
    /// input until after the resize, so it cannot read its size before the host has applied it.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ResizeReachesTheChildAfterTheRelease(bool outOfBand)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        if (!File.Exists(powershell))
            return;

        await using var session = Pty.Start(new PtyStartInfo
        {
            FileName = powershell,
            // [Console]::Out, not Write-Output, for which Windows PowerShell loads a module: started by an x64 test process
            // under emulation on ARM64, with that process's environment, it read the line and then wrote nothing for 30 s.
            Arguments = ["-NoLogo", "-NoProfile", "-Command", "[Console]::In.ReadLine() | Out-Null; $s = $Host.UI.RawUI.WindowSize; [Console]::Out.Write((\"SIZE:{0}:{1}\" -f $s.Width, $s.Height))"],
            Size = new(120, 30),
            ConPty = outOfBand ? Library() : null,
        });
        session.Resize(new(100, 40));
        await session.WriteInputAsync("go\r");

        // Read by hand rather than through a completion, so a child that never answers fails with what it wrote.
        var output = new StringBuilder();
        using (var cts = new CancellationTokenSource(Timeout))
        {
            try
            {
                await foreach (var chunk in session.ReadOutputAsync(cts.Token))
                    output.Append(Encoding.UTF8.GetString(chunk.Data.Span));
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // Reported below with what arrived.
            }
        }

        var text = output.ToString();
        await Assert.That(text).Contains("SIZE:100:40").Because($"the child wrote {Escape(text)}");
        var status = await session.WaitForExitAsync().WaitAsync(Timeout);
        await Assert.That(status.ExitCode).IsEqualTo(0);
    }

    // ---------------------------------------------------------------- Clear

    /// <summary>
    /// <see cref="PtyTerminal.Clear"/> empties the out-of-band host's buffer: the host emits nothing for it, as the
    /// frontend has already cleared its own display, but the next output is placed at the top of the screen instead
    /// of below what the host would otherwise still hold.
    /// </summary>
    [Test]
    public async Task ClearEmptiesTheHostBufferSoTheNextOutputStartsAtTheTop()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var output = new StringBuilder();
        await using var terminal = PtyTerminal.Start(Shell() with { ConPty = Library() }, new PtyTerminalOptions
        {
            Output = (data, _) =>
            {
                lock (output)
                    output.Append(Encoding.UTF8.GetString(data.Span));

                return ValueTask.CompletedTask;
            },
        });

        await WaitForAsync(output, ">");
        await terminal.WriteInputAsync("echo AAAA\r");
        // The command's output and then the next prompt: under CPU oversubscription the prompt arrived only after the
        // clear, so it, not the next command, was what started at the top (1 of 1 loaded runs). The output is found after
        // the echoed command, not by its line end, which a host may draw as a cursor position instead of CR LF.
        var printed = await WaitForAsync(output, "AAAA", await WaitForAsync(output, "echo AAAA"));
        await WaitForAsync(output, ">", printed);
        int mark;
        lock (output)
            mark = output.Length;

        terminal.Clear();
        // The clear travels on the host's signal pipe and input on its input pipe, with no ordering between them; the
        // host applies the clear within milliseconds, and a user types the next command long after. Typing at once
        // raced the clear and lost in 1 of 1 runs.
        await Task.Delay(500);

        await terminal.WriteInputAsync("echo BBBB\r");
        await WaitForAsync(output, "BBBB", await WaitForAsync(output, "echo BBBB", mark));
        string afterClear;
        lock (output)
            afterClear = output.ToString(mark, output.Length - mark);
        await Assert.That(afterClear.Contains(CursorHome, StringComparison.Ordinal)).IsTrue()
            .Because($"the host's buffer is empty after the clear, so the next output starts at row 1; output was {Escape(afterClear)}");

        await terminal.WriteInputAsync("exit\r");
        await terminal.Completion.WaitAsync(Timeout);
    }

    /// <summary>The in-box ConPTY exposes no clear operation: the call is a no-op and output continues where it was.</summary>
    [Test]
    public async Task ClearIsANoOpOnTheInBoxConPty()
    {
        if (!OperatingSystem.IsWindows())
            return;

        await using var session = Pty.Start(Shell());
        using var cts = new CancellationTokenSource(Timeout);
        await using var reader = session.ReadOutputAsync(cts.Token).GetAsyncEnumerator();
        var output = new StringBuilder();
        await ReadUntilAsync(reader, output, ">");
        await session.WriteInputAsync("echo AAAA\r", cancellationToken: cts.Token);
        // The output is found after the echoed command, not by its line end: from the 2026-11 update on build 26200 the
        // in-box host draws the move to the next line as a cursor position (ESC[3;1H), where earlier builds send CR LF.
        var printed = await ReadUntilAsync(reader, output, "AAAA", await ReadUntilAsync(reader, output, "echo AAAA"));
        await ReadUntilAsync(reader, output, ">", printed);
        var mark = output.Length;

        session.Clear();
        await Task.Delay(500);

        await session.WriteInputAsync("echo BBBB\r", cancellationToken: cts.Token);
        await ReadUntilAsync(reader, output, "BBBB", await ReadUntilAsync(reader, output, "echo BBBB", mark));
        await Assert.That(output.ToString(mark, output.Length - mark).Contains(CursorHome, StringComparison.Ordinal)).IsFalse();

        await session.WriteInputAsync("exit\r", cancellationToken: cts.Token);
        await session.WaitForExitAsync().WaitAsync(Timeout);
        while (await reader.MoveNextAsync())
        {
        }
    }

    [Test]
    public async Task ClearIsANoOpOnUnix()
    {
        if (OperatingSystem.IsWindows())
            return;

        await using var session = Pty.Start(new PtyStartInfo { FileName = "sh", Arguments = ["-c", "IFS= read -r _"] });
        session.Clear();
        await Assert.That(session.HasExited).IsFalse();
        session.Kill();
        await session.WaitForExitAsync().WaitAsync(Timeout);
    }

    [Test]
    public async Task ClearAfterDisposeThrows()
    {
        var session = Pty.Start(Exits(0));
        await session.WaitForExitAsync().WaitAsync(Timeout);
        await session.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => session.Clear());

        var terminal = PtyTerminal.Start(Exits(0), new PtyTerminalOptions { Output = static (_, _) => ValueTask.CompletedTask });
        await terminal.Completion.WaitAsync(Timeout);
        await terminal.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => terminal.Clear());
    }

    // ---------------------------------------------------------------- Teardown

    /// <summary>Starts and teardowns on the out-of-band ConPTY leak no handle.</summary>
    [Test]
    [NotInParallel]
    public async Task StartAndTeardownLeakNothing()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var library = Library();
        await AssertNoLeakAsync(async () =>
        {
            await using var session = Pty.Start(Exits(0) with { ConPty = library });
            var output = ReadAllTextAsync(session);
            await session.WaitForExitAsync().WaitAsync(Timeout);
            await output.WaitAsync(Timeout);
        });
    }

    // ---------------------------------------------------------------- Helpers

    private static ConPtyLibrary Library() =>
        ConPtyLibrary.TryLoadFromApplicationDirectory()
        ?? throw new InvalidOperationException(
            "conpty.dll is not staged in the test output; the Microsoft.Windows.Console.ConPTY package reference places it under runtimes\\win-<arch>\\native.");

    private static PtyStartInfo Shell() => new() { FileName = ComSpec(), Arguments = ["/k"], Size = new(120, 30) };

    /// <summary>The name of the subdirectory <c>conpty.dll</c> looks in after its own directory.</summary>
    private static string OperatingSystemArchitecture() => RuntimeInformation.OSArchitecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "x86",
        var other => throw new PlatformNotSupportedException($"No ConPTY host for {other}."),
    };

    private static PtyStartInfo WindowsCommand(string command) => new() { FileName = ComSpec(), Arguments = ["/c", command], Size = new(120, 30) };

    private static string ComSpec() => Environment.GetEnvironmentVariable("ComSpec") ?? @"C:\Windows\System32\cmd.exe";

    private static PtyStartInfo VtProbeChild() => new()
    {
        FileName = TestExecutable,
        Environment = new Dictionary<string, string?> { [VtProbeChildVariable] = "1" },
        Size = new(120, 30),
    };

    private static string Escape(string text) => text.Replace("\e", "\\e").Replace("\r", "\\r").Replace("\n", "\\n");

    /// <summary>
    /// Whether this Windows build's <c>kernel32.dll</c> exports <c>ReleasePseudoConsole</c>, probed here independently of
    /// MiniPty's own lookup so that a lookup that silently fails is caught.
    /// </summary>
    private static bool InBoxExportsRelease() =>
        NativeLibrary.TryGetExport(NativeLibrary.Load("kernel32.dll"), "ReleasePseudoConsole", out _);

    /// <summary>
    /// Waits until <paramref name="text"/> appears in <paramref name="output"/> at or after <paramref name="start"/>, and
    /// returns the index just past it.
    /// </summary>
    private static async Task<int> WaitForAsync(StringBuilder output, string text, int start = 0)
    {
        var deadline = Environment.TickCount64 + (long)Timeout.TotalMilliseconds;
        while (true)
        {
            lock (output)
            {
                var at = output.ToString().IndexOf(text, start, StringComparison.Ordinal);
                if (at >= 0)
                    return at + text.Length;
            }

            if (Environment.TickCount64 >= deadline)
                throw new TimeoutException($"'{Escape(text)}' did not arrive; output was {Escape(output.ToString())}");

            await Task.Delay(20);
        }
    }

    /// <summary>
    /// Reads until <paramref name="text"/> appears at or after <paramref name="start"/>; returns the index past it. A
    /// reader canceled by its timeout fails with what arrived, as <see cref="WaitForAsync"/> does.
    /// </summary>
    private static async Task<int> ReadUntilAsync(IAsyncEnumerator<PtyOutputChunk> reader, StringBuilder output, string text, int start = 0)
    {
        while (true)
        {
            var at = output.ToString().IndexOf(text, start, StringComparison.Ordinal);
            if (at >= 0)
                return at + text.Length;

            bool more;
            try
            {
                more = await reader.MoveNextAsync();
            }
            catch (OperationCanceledException exception)
            {
                throw new TimeoutException($"'{Escape(text)}' did not arrive; output was {Escape(output.ToString())}", exception);
            }

            if (!more)
                throw new InvalidOperationException($"Output ended before '{Escape(text)}': {Escape(output.ToString())}");

            output.Append(Encoding.UTF8.GetString(reader.Current.Data.Span));
        }
    }

    /// <summary>
    /// Starts <paramref name="startInfo"/> and checks that a new child of this process named <paramref name="host"/>
    /// appears with it and ends with it. Children are told apart by process id, so hosts of other sessions, which
    /// other test classes start and end meanwhile, do not count.
    /// </summary>
    private static async Task AssertSessionRunsUnderAsync(PtyStartInfo startInfo, string host)
    {
        var before = ChildProcesses(host);
        var started = new HashSet<uint>();

        await using var session = Pty.Start(startInfo);
        var output = ReadAllTextAsync(session);
        await Assert.That(await WaitUntilAsync(() => (started = ChildProcesses(host)).Except(before).Any(), Timeout)).IsTrue()
            .Because($"a {host} child of this process should host the session");
        started.ExceptWith(before);

        await session.WriteInputAsync("exit\r");
        await session.WaitForExitAsync().WaitAsync(Timeout);
        await output.WaitAsync(Timeout);
        await Assert.That(await WaitUntilAsync(() => !ChildProcesses(host).Overlaps(started), Timeout)).IsTrue()
            .Because($"the {host} should end with the session");
    }

    /// <summary>Process ids of the children of this process named <paramref name="exeName"/>, from a Toolhelp snapshot.</summary>
    private static HashSet<uint> ChildProcesses(string exeName)
    {
        var snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            throw new Win32Exception();

        try
        {
            var self = (uint)Environment.ProcessId;
            var children = new HashSet<uint>();
            var entry = new ProcessEntry { dwSize = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
            {
                if (entry.th32ParentProcessID == self && string.Equals(entry.szExeFile, exeName, StringComparison.OrdinalIgnoreCase))
                    children.Add(entry.th32ProcessID);
            }

            return children;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    /// <summary>
    /// Makes this test executable the VT probe child when <see cref="VtProbeChildVariable"/> is set: it writes every
    /// probe sequence and exits. Runs before the test framework starts; in a test run the variable is unset and this
    /// returns at once.
    /// </summary>
    [ModuleInitializer]
    internal static void RunAsVtProbeChildWhenAsked()
    {
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable(VtProbeChildVariable) is not null)
            Environment.Exit(RunVtProbeChild());
    }

    private static int RunVtProbeChild()
    {
        var stdout = GetStdHandle(StdOutputHandle);
        if (GetConsoleMode(stdout, out var mode))
            SetConsoleMode(stdout, mode | EnableVirtualTerminalProcessing | DisableNewlineAutoReturn);

        using var output = System.Console.OpenStandardOutput();
        foreach (var (_, sequence, _) in VtProbes)
        {
            output.Write(Encoding.UTF8.GetBytes(sequence));
            output.Write("\r\n"u8);
        }

        output.Flush();
        // Lets the host render the last frame before its client count drops to zero.
        Thread.Sleep(100);
        return 0;
    }

    private const int StdOutputHandle = -11;
    private const uint EnableVirtualTerminalProcessing = 0x0004;
    private const uint DisableNewlineAutoReturn = 0x0008;
    private const uint Th32CsSnapProcess = 0x2;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(IntPtr hSnapshot, ref ProcessEntry lppe);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(IntPtr hSnapshot, ref ProcessEntry lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary><c>PROCESSENTRY32W</c>.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }
}
