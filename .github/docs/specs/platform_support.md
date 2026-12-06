# Platform Support Specification

Supported platforms, how MiniPty is verified on them, and platform-level lessons. For OS-level details see [pty_crossplatform.md](../references/pty_crossplatform.md).

## Supported Platforms

| OS | Backend | Minimum |
|---|---|---|
| Windows | ConPTY (`CreatePseudoConsole`), or an out-of-band ConPTY the application supplies (`PtyStartInfo.ConPty`) | Windows 10 1809+ (build 17763), Windows 11, Windows Server 2019+ |
| Linux | `clone(CLONE_VM \| CLONE_VFORK)` + `execve` through native shim | glibc 2.27+ (`linux-x64`, `linux-arm64`), musl 1.2.3+ (`linux-musl-x64`, `linux-musl-arm64`) |
| macOS | `posix_spawn` + `minipty_spawn_helper` through native shim | macOS 12.0+, declared by every binary |
| FreeBSD (experimental) | `fork` + `execve` through native shim | Built from source only |

**The native files are built at those minimums.** `scripts/build-native-package.sh` builds each file against its minimum and fails a build whose result needs a newer one. The Linux minimums are the .NET 10 runtime's own. macOS 12.0 is the target that NativeAOT links applications for, so linking the archive does not warn. Each Linux build runs on a runner of its own architecture, never under emulation.

**FreeBSD is experimental.** The suite runs only in a FreeBSD 14.5 amd64 guest under QEMU, with a community build of .NET 10. On arm64 the shim is only compiled. Nothing has run on FreeBSD hardware. The package ships no FreeBSD binary, so through the package `Pty.Start` fails because the shim cannot load. MiniPty works on FreeBSD only when built from source.

**`Pty.IsSupported` reports whether the OS has pseudo-terminals that MiniPty can drive**, not whether this build ships a binary for it. So it is `true` on FreeBSD. On Windows it also checks for build 17763, where ConPTY first shipped. .NET 10 also runs on earlier builds (Windows 10 1607, Windows Server 2012, 2012 R2, and 2016). There `IsSupported` is `false`, and `Pty.Start` throws `PlatformNotSupportedException` instead of failing on the missing `CreatePseudoConsole` export. The check also applies with an out-of-band ConPTY, because whether one runs on an earlier build is not verified. Hosted runners cannot run those builds, so a test pins the build number.

**Policies:**

- MiniPty uses no winpty and no third-party PTY binaries. Backends are in-process interop plus the small Unix native shim. Bundled helpers add environment dependencies and do not fit NativeAOT single-binary deployment.
- The application supplies the out-of-band ConPTY (`conpty.dll` plus `OpenConsole.exe` from `Microsoft.Windows.Console.ConPTY`), and MiniPty never ships it ([Out-of-band ConPTY](core_session.md#out-of-band-conpty)). MiniPty is verified against package version `1.25.260930003`, pinned in `Directory.Packages.props` for its tests and Windows samples only.
- Pipe redirect is not a PTY. Children report that they are not on a TTY. On Windows, TUI tools need a ConPTY-backed start.

## Verification

CI runs `tests/MiniPty.Tests` on each target below. It also runs the [old-kernel](#old-linux-kernels) and [FreeBSD](#freebsd-guest) checks.

| Target | What it adds |
|---|---|
| Linux, macOS, and Windows hosted runners | The supported platforms. |
| Windows Server 2022 (build 20348) | The only hosted build before Windows 11 24H2 (build 26100). The in-box paths for a `kernel32.dll` without `ReleasePseudoConsole` run there. |
| A 32-bit process on x64 Windows (`win-x86`, self-contained, so the runner needs no 32-bit .NET) | The out-of-band console host that a 32-bit `conpty.dll` needs on 64-bit Windows. |
| An x64 process on ARM64 Windows (`win-x64`, self-contained) | The x64 out-of-band console host staged beside its DLL, emulated like the process. |

No hosted runner covers build 17763 (the minimum), 32-bit Windows, or a 32-bit process on ARM64 Windows.

Tests assert properties, not golden byte captures, to reduce OS and timing flake. They cover TTY semantics, start and decode, staged EOF with and without bytes, concurrent reads, the cancellation contract, and resize. On Windows they cover both ConPTYs, which console host runs a session, and the end of output after MiniPty releases the console server.

**Package smoke.** `samples/SingleFiles/NuGetSmoke.cs` checks the packed packages, not the sources. On every test runner it starts a child through the packages, under `dotnet run` and as a NativeAOT executable. On Windows it checks that the package's build targets staged `OpenConsole.exe` beside `conpty.dll`, then runs the child on both ConPTYs. It also runs on x64 and arm64 in:

- macOS 15, the oldest macOS that .NET 10 supports.
- An AlmaLinux 8 container: glibc 2.28, the oldest glibc that .NET 10 supports.
- Alpine 3.21 containers, for the musl files.

The containers copy .NET 10 from a digest-pinned official SDK image, so they need no installer download. The smoke still runs in the target distribution, so it verifies that distribution's dependencies.

### Windows Server 2022

Build 20348 is the only build before Windows 11 24H2 that was measured. `scripts/conpty-close-probe.cs` measures its ConPTY through `kernel32.dll` alone, so a failure there can be told apart from MiniPty's own. Its in-box ConPTY differs from build 26100 ([Out-of-band ConPTY](../references/pty_crossplatform.md#out-of-band-conpty)):

| # | Difference | What MiniPty does |
|---|---|---|
| 1 | Closing a pseudo-console waits until its console host exits. | Closes on a thread of its own, not the thread pool, and no thread waits for the close. The post-exit drain counts the close as done when it returns, or 1 s after the request ([Post-exit drain](../references/pty_crossplatform.md#post-exit-drain)). Disposal keeps MiniPty's end of the output open until the console host ends, for up to 1 s. A console host whose write finds that end closed can wait forever. |
| 2 | A resize sent before the console host attached its first client can be lost. | Sends the size again once the output shows that the client is attached. |
| 3 | A console host whose inherit-cursor query gets no answer never exits. | Answers the query when the transport closes. |
| 4 | For a child that writes nothing, the console host writes nothing until the pseudo-console closes, then writes its frame. | A one-shot completion does not wait for its first read. The post-exit drain closes after 100 ms of quiet ([lifecycle lessons](lifecycle.md#lessons-learned)). A close at the drain's first tick after the exit lost no output on this build. |
| 5 | Each pseudo-console leaves the creating process one handle to its exited `conhost.exe`, also when no child ran. | Cannot close it, so leak checks there skip handles to exited console hosts. A handle that MiniPty leaks still counts, because MiniPty never opens a console host. |

MiniPty applies mitigations 1 to 4 to every in-box ConPTY without `ReleasePseudoConsole`. So Windows 10 and Windows 11 before 24H2 get them too, unmeasured.

The build 20348 console host also draws in two ways that MiniPty cannot change. It forwards neither the alternate screen (`ESC[?1049h`) nor the hidden cursor (`ESC[?25l`). After a row that fills the width, it sends `ESC[K` and then the next row with no line feed. xterm ends the pending wrap at `ESC[K`, so there that row starts one column to the left. The TUI smoke checks exact cells, so it does not run on this build. The WinUI and Avalonia smokes still run.

### Old Linux kernels

CI's Linux jobs run on hosted kernels that have every call MiniPty uses. A container runs on its host's kernel, so an old distribution's image does not test an old kernel. Two methods make the fallbacks run.

**seccomp, in CI.** `scripts/run-tests-under-seccomp.sh` runs the whole suite on x64, with glibc and with musl, under each profile in `scripts/seccomp/`:

| Profile | The kernel refuses | So the suite exercises |
|---|---|---|
| `old-kernel` | What a kernel before 4.13 lacks: `TIOCGPTPEER`, `CLONE_PIDFD`, `waitid(P_PIDFD)`, `pidfd_open`, `pidfd_send_signal`, `close_range`, `clone3` | Sessions with no pidfd |
| `no-clone-pidfd` | `CLONE_PIDFD` only | A pidfd that the start opens by pid |
| `no-waitid-pidfd` | `waitid(P_PIDFD)` only, as Linux 5.2 and 5.3 do | Children with pidfds, reaped by pid |

Before the suite, `scripts/seccomp/seccomp-probe.c` checks that the profile refuses each call it names and allows all others. Under Docker's default profile the probe must fail. Without these checks, a profile that stopped matching after a C library or Docker change would let the suite pass on the newer paths.

**QEMU, by hand.** A filter cannot make the kernel ignore a flag or tell a pidfd from another descriptor. `scripts/old-kernel-qemu/run.sh` boots Linux 4.9, 5.2, or 5.3 and runs the suite, or traces the start with `strace`. Run it with both C libraries before a release that changes the Linux start, the exit watcher, or the reap.

- Linux 4.9 ignores `CLONE_PIDFD`, so its sessions have no pidfd.
- On 5.2 epoll refuses pidfds, so the exit watcher polls.
- On 5.2 and 5.3 `waitid(P_PIDFD)` fails, so children are reaped by pid.

Under `strace` some dispose tests miss the 1 s grace kill, because `strace` stops every write of their hung-up child. They pass without it.

### FreeBSD guest

No hosted runner runs FreeBSD, and Microsoft publishes no .NET for it. CI covers it in two ways:

- **Compile check.** `scripts/freebsd/compile-check.sh` compiles the shim against FreeBSD 14.4 and 15.1, the oldest and newest supported releases, on amd64 and arm64, with warnings as errors. It also links a program against the shim, so a function that FreeBSD's libraries lack fails too. The library's own link cannot catch that, because FreeBSD defines `environ` in a program's startup code.
- **Tests.** `scripts/freebsd/run-tests-in-qemu.sh` boots FreeBSD 14.5 under QEMU and runs the suite. The guest compiles the shim with its own `cc`, as `MiniPty.csproj` does on FreeBSD. FreeBSD's packages stop at .NET 9, so the guest uses a community build of .NET 10 (github.com/Thefrank/dotnet-freebsd-crossbuild), pinned by hash and used only inside the guest.

### Benchmarks

The README holds the published tables ([Performance](../../../README.md#performance)). `scripts/UpdateReadmeBenchmarks.cs` copies them cell for cell from one full run's reports, so the linked run shows the same numbers. Edit only the prose around the `<!-- benchmark:<name>:start -->` and `end` markers.

The PTY benchmarks come in two kinds. Do not compare numbers across them.

| Kind | Classes | Each operation | What the time says |
|---|---|---|---|
| Startup | `PtyStartupBenchmarks`, `PtyConPtyBenchmarks`, `PtyWebSocketBenchmarks` | Starts a child, reads its output, waits for its exit | Start and exit cost, set mostly by process creation and on Windows by the console host. Read these for start cost and allocations only. |
| Steady state | `PtyThroughputBenchmarks`, `PtyLatencyBenchmarks` | Runs on one session that started before the first operation | Output throughput (`MiB/s`) and keystroke round trip (percentiles) through the PTY |

- Both kinds use `MiniPty.Benchmarks.Child` on every OS. OS-specific children change latency, bytes on the wire, and ConPTY read sizes, so CI would compare harness noise instead of library cost. The startup `Echo` and `Exit0` scenarios still use the OS shell.
- On Windows `PtyConPtyBenchmarks` and the steady-state classes run on the in-box and the out-of-band ConPTY (`ConPty` parameter `in-box`, `out-of-band`, and elsewhere `none`).
- The latency percentiles keep every outlier, one keystroke per iteration, with tiered compilation off. So they include the slow keystrokes that a user notices, and no JIT work.
- Persistent streaming, one-shot, and capture paths are separate categories. They differ in pump ownership, buffering, and drain, and one number would hide regressions.
- `scripts/compare-benchmark-allocations.ps1` fails when allocated bytes exceed the recorded baseline. Refresh the baseline only when an intentional lifecycle change alters the measured path, and record the reason.

**Comparison target.** The steady-state classes also run Porta.Pty, the maintained .NET PTY library closest to MiniPty. The harness gives it the same child, terminal size, and marker scan, and a 16 KiB read buffer like MiniPty's ring. Only the benchmark project references it. The methods are `MiniPty` (the baseline), `PortaPty` (Porta.Pty's default mode: blocking pipes, so each `ReadAsync` holds a thread-pool thread), and `PortaPtyAsyncIo` (`UseAsyncIo`: no thread held while idle).

**Jobs.** Each steady-state case runs on the whole machine (`AllCpus`) and, on Linux and Windows, on logical CPUs 0 and 1 (`TwoCpus`). `TwoCpus` brings a hosted runner's scarcity to a large machine. There, a library that hands each chunk to another thread finds an idle thread spinning for it, and looks faster than it is on CI. Both classes report thread-pool work items per operation (`Completed Work Items`). The throughput class also reports the benchmark process's CPU time (`Process CPU`), without the child or the console host. A hand-off shows in these columns even where spare CPUs hide it from the time. The latency class has no CPU column, because BenchmarkDotNet forces a full collection around each iteration, and that would be most of the figure. To reproduce CI's ranking on a desktop, disable the pool's spinning (`DOTNET_ThreadPool_UnfairSemaphoreSpinLimit=0`) or pin the process to one core.

## Platform-specific Test Constraints

These are verification choices, not API requirements. Each one broke CI when it was ignored. For the EOF rules of `SendEof` on each OS, see [EOF](lifecycle.md#eof).

| OS | Rule in tests | Because |
|---|---|---|
| Linux | Use `sh -c`, or start utilities directly. | `bash -lc` on a PTY often stays interactive after `-c`. |
| Linux | Query the size with `stty size`. | GNU `stty rows` and `stty columns` with no argument set the size. |
| Linux (Alpine) | Use shell builtins and busybox utilities. | The image has no `perl` or `python`, which hosted runners have. |
| Unix | A test's own child must be gone. Any other process has ended once it is gone or a zombie. | `kill(pid, 0)` succeeds on a zombie, and a job container's first process never reaps. |
| Linux (CI) | Keep executable fixtures under `AppContext.BaseDirectory`, not `/tmp`. | Hosted runners may mount `/tmp` with `noexec`. |
| Linux (CI) | `[Retry(3)]` on tests that write a script and execute it at once. | A child that another test forks meanwhile holds the script's write descriptor, so the exec fails with `ETXTBSY`. |
| Linux (CI, Alpine) | `[Retry(3)]` on the test that checks that idle sessions hold no ring. A driver whose idle sessions hold rings still fails every attempt. | The count is process-wide, and once it counted one ring more that no session held. The holder was not found. |
| Linux | Close the transport while the child runs to test that end of output fails queued writes. | A tty can take queued input after the child exits. |
| Linux | Find a master by `tty-index` in `/proc/self/fdinfo/<fd>`. Return early where it is missing. | Descriptor numbers are reused, and fdinfo has no `tty-index` before Linux 4.14. |
| Linux | Double bounds on loop passes where epoll cannot watch pidfds. | The exit watcher then polls each child every 10 ms on the loop. |
| Linux 4.9 (QEMU) | Credit the random pool (`RNDADDENTROPY`) before the tests. | `getrandom` blocks until the pool is ready, which never happens in an idle 4.9 VM. |
| Unix | A test that injects a loop failure reads the session only after the loop failed it, and bounds the read with its timeout. | A consumer that reads inline can take the output first, then wait forever. |
| Unix | To test the explicit `SIGHUP`, set `CLOCAL` in the child, or hold a duplicate master (Linux). | Closing the last master reference already hangs up the session leader. |
| Unix | Children that trap `HUP` loop on `sleep 0.1`. | A shell runs a trap only when its foreground command returns. |
| Any | Block the child until after `Resize` before it reads its size. | Otherwise it can see the old size. |
| macOS | Use short complete lines where a write must wait or EOF follows a partial line. | The canonical tty keeps 1,024 bytes of a line and drops the rest, LF and EOT included. |
| macOS | Fold `\r\r\n` into `\r\n` in exact comparisons. The flood probe lets a read exceed the expected count by up to one byte per KiB, never fall short. | When the 1 KiB output queue fills right after a CR, the tty writes CR CR LF. That happens only when the reader falls behind, at most once per KiB. |
| macOS | Test the child's last output with a zsh child. | Loss at exit shows only when the exit is the last close, and bash's exit was not, for a reason not identified. |
| macOS | Wait until the terminal's name no longer has the inode it had while the session ran. | A parallel test can take a freed name at once, and each terminal gets a new inode. |
| macOS | Hang-up discard tests write 256 KiB and do not run in parallel with each other. | A 1 KiB master makes discard as slow as the reader's turnaround, and sessions share that rate. |
| macOS (CI) | Frame-size tests skip when output came below the burst rate ([terminal lessons](terminal.md#lessons-learned)). | A hosted Intel runner can be several times slower from one run to the next. |
| macOS (CI) | Latency tests warm up and pause a millisecond before each keystroke. | A loop that never waits measures its own thread: preemption, recompilation, and first calls. |
| Windows | Prefer Windows PowerShell to `pwsh`, and start system tools by full path. | `pwsh` is optional on runners, and a bare `find` can resolve to another program. |
| Windows | Test the EOF chord after a short partial line. | The console gives a line longer than the reader's buffer to the reader without CR, so the next Ctrl+Z ends input. |
| Windows | Prove backpressure with a write that stays pending for 500 ms. | ConPTY's input pipe is also full while the console host is only busy. |
| Windows | Find a session's console host by a new child process id that appears and later disappears. | Console hosts of other sessions start and end meanwhile. |
| Windows | The test host declares `longPathAware`. Long-path tests return early where the machine forbids long paths. | A program under a path of 260 characters or more starts only then. |
| Windows | Run benchmarks from a short path, with no other copy of the project under the repository. | BenchmarkDotNet's nested build paths near 260 characters, and it refuses to build beside another copy. |
| Windows 11 build 26200 (2026-11 update) | Find a command's output after its echoed command line, not by its line end. | The in-box console host moves to the next line with `ESC[3;1H`, not CR LF. |
| Windows (CI) | Assert that every byte arrives and no chunk exceeds the ring, not a chunk count. | Hosted runners slice ConPTY output differently under load. No count separates a slow console host from a reader that does not coalesce. |
| Windows (CI) | Tests that start the test executable as a descendants child run one at a time, with a 60 s start bound. | Several such starts at once time out on hosted runners. |
| Windows (CI) | Count threads outside the pool and thread-pool threads apart. | The pool adds threads under load and retires them only after 20 s idle. |
| Windows (CI) | After `Resume()`, bound silence, not the drain, and report the session's state on failure. | A pause and resume test rarely timed out on ARM64 runners. No lost wake was found, and the runner itself was not measured. |
| Windows (CI) | Tests that pace reads against the 500 ms quiet period run alone. | Beside the parallel suite a paced reader overran the quiet period, and the drain took it as silence. |
| Windows (CI, x64 on ARM64) | PowerShell children write through `[Console]`, not cmdlets that load a module. | `Write-Output` stalled in an emulated x64 test process. Why is not known. |
| FreeBSD (CI, QEMU) | `[Retry(3)]` on tests that read a 32 KiB burst exactly, and on the read-ahead tests. A loss on every attempt still fails. | FreeBSD discards an exiting child's unread output after a second without a read. Under emulation the loop thread can stop that long ([FreeBSD](#freebsd)). |

## Lessons Learned

### Native build and start

- **Symbol versions follow the build host's C library, not the source.** A shim built on glibc 2.39 needed `GLIBC_2.38` through C23 redirects and re-versioned symbols. So the build host sets the minimum, and the build checks the result.
- **Old headers silently compile out what their macros guard.** `close_range` compiled out against headers without `SYS_close_range`. The shim defines such system call numbers itself and lets the kernel decide.
- **The C library cannot reset its own signals, and an ignored signal survives exec.** A musl .NET host had signal 34 ignored, which musl's `sigaction` cannot reset. So the Linux child resets signals 1 to 64 with `rt_sigaction`, and fills the blocking mask by hand, because `sigfillset` skips the same signals.
- **The Linux and FreeBSD children mark inherited descriptors close-on-exec.** Where `close_range` fails, as on Linux before 5.11 or under seccomp, the child marks them one by one. It stops at the lower of the descriptor limit and 65536 (4096 if the limit is unknown). A descriptor above that bound reaches the child unless it is close-on-exec.
- **macOS starts children through a helper, because `posix_spawn` alone gives no controlling terminal.** `forkpty` from a multithreaded host hit burst PTY limits and a fragile `fork`. The helper's exec costs 1.2 to 5.6 ms per start on hosted runners.
- **macOS `posix_openpt` fails with `ENXIO` both for a moment and at the PTY cap.** Under concurrent opens it can set errno to `-ENXIO`, which the shim retries. `kern.tty.ptmx_max` (511 by default, 999 at most) counts every terminal on the machine, so 1,000 sessions need a raised limit.
- **A variadic `ioctl` is unsafe through P/Invoke on macOS ARM64.** So resize runs in `libminipty_unix`.
- **A .NET host started with its standard descriptors closed has them taken before `Main`.** So no test covers a slave that lands in 0 to 2 in the Linux child. Such a test would need a host written in C.

### FreeBSD

- **On FreeBSD the host never opens the slave.** If another process holds the slave when the session leader exits, the exit revokes the terminal and discards unread output. Close-on-exec was not enough, because a process forked on another thread holds every host descriptor until its exec.
- **On FreeBSD an exiting child's output survives only while the master is read at least once a second.** So the loop reads ahead for an exiting child while its ring is full ([Post-exit drain](../references/pty_crossplatform.md#post-exit-drain)).
- **A stop of the loop thread can still lose output on FreeBSD.** Under QEMU without KVM the loop thread stopped for up to 1.1 s. The read-ahead cannot cover a loop that does not run.
- **FreeBSD's `head` is a poor test child.** Its helper processes inherit the terminal, so its exit may not be the last close, and the revoke discards output. Tests use `dd`.
- **FreeBSD's tty differs in ways that tests must not assume away.** It erases a whole UTF-8 character only while it echoes, and drops the rest of an overlong canonical line. Opening a slave again clears a kqueue end of file. `ptsname` returns one buffer per process, so tests use `ptsname_r`.

### Output reading

On Unix the loop is the I/O loop on the exit watcher's thread ([Output pump](../references/pty_crossplatform.md#output-pump)). On Windows it is the thread that waits on MiniPty's completion port.

- **On Unix a consumer that keeps up reads the master itself.** Signals once per loop pass, larger reads, and a level-triggered interest beside inline reads each lost throughput or made the loop spin. The consumer arms a self-disarming registration only when it is about to wait.
- **A consumer that reads inline must not skip the loop's free-space wake.** Without it, the loop's arm after a park overwrote the consumer's arm, and the first flood deadlocked.
- **A macOS flood is 1,024 turnarounds per MiB, so the reader's wake path sets its speed.** A hand-off of each 1 KiB chunk to another thread was the main cost. So the consumer waits on the master itself while the child streams.
- **Do not retry a read before the wait.** A retry doubled a C reader's speed. In MiniPty the same retry took the CPU that the child needed to refill the master, and lost on every load. Decide on the library's own harness, not on a standalone probe.
- **A wait that times out holds a thread-pool thread, so the consumer waits only while the child streams.** A full read starts the streaming state, and a wait that brings nothing ends it. A rule that waited only after a full read lost a third of a flood, because a flood's reads are often short.
- **On Linux the consumer waits only after the child has streamed 32 KiB, for 200 μs.** A read of 1 to 4 KiB can be all that the child wrote. A wait after it held a thread-pool thread in native code for the whole timeout. Only whole reads (4,095 bytes) count. A burst over 32 KiB still costs one wait ([next_todo.md](../next_todo.md#open)).
- **The ring's capacity does not limit a flood, so it stays at 16 KiB.** 16, 32, and 64 KiB measured alike on Linux and Windows, where the terminal or ConPTY sets the pace. macOS was not measured.
- **On Windows the consumer does not read the pipe, and one thread waits on a completion port of MiniPty's own.** ConPTY renders more slowly than a consumer reads, so inline reads found the pipe empty and lost on two CPUs. MiniPty still trails Porta.Pty's default mode there ([next_todo.md](../next_todo.md#open)).
- **The Windows loop's busy share is not a throughput limit.** Two processes with two loops moved the same total as one, because the flood rate falls with the number of ConPTY floods on the machine. More loop threads would add only threads.
- **A terminal under a flood can drop echoes.** In the FreeBSD guest about a third, and on macOS about half, of keys typed into a flooding session never echoed, while all output arrived. A plain PTY reader lost as many on macOS, so the terminal drops them.

### Benchmarks and measurement

- **Compare libraries within one run, and judge them over many runs or rounds.** Machine state moved absolute figures by 20%, more than the libraries differ. CI's macOS runner varies by 2× between runs, so judge it by MiniPty's own throughput and per-iteration times. A ratio to Porta.Pty carries Porta.Pty's variance too, and one run's ratio, the README's included, can reflect a fast or a stalled Porta.Pty run.
- **Judge Ctrl+C during a flood over many rounds.** On Linux under WSL its timing is bimodal for every library and child, so five rounds pointed at the wrong library. The slow mode belongs to the VM and its host, not to a library.
- **The in-box ConPTY's keystroke time depends on the gap since the previous echo.** Its console host answers at most once per frame of about 8 ms. So BenchmarkDotNet's forced collection, whose length depends on each library's heap, moves the figure, which compares libraries only roughly.
- **The in-box ConPTY at times withholds rendered output until its screen changes again.** The harness sends a keystroke to a flood that is 5 s overdue. A frontend can meet the same delay.
- **ConPTY sends only changed cells, so a benchmark's markers must change every cell that it looks at.** The two end markers differ in every position, and each echo overwrites column 0 with an alternating byte.
- **A few bytes per operation are not an allocation per operation until a probe outside the benchmark shows one.** BenchmarkDotNet's `Allocated` counts every thread. A thread-pool thread added mid-run, the first use of `TaskScheduler`, tiered compilation, and BenchmarkDotNet's own wait on a pending `ValueTask` all appeared this way.
- **Compare allocations with each class's default job only.** `--job short` adds a second job, and the compare script prefers `ShortRun`, which reports higher allocations on spawn-heavy benchmarks with no code change.
- **Measure an allocation baseline in the same checkout path, over several runs.** Start allocations grow with path lengths, and async paths jitter by about 50 to 400 B. On Linux the streaming benchmarks' child is usually not yet reaped at disposal, so that disposal path lands in their figures.
- **Measure idle sessions after a settle, in totals, and against a window with no session.** Memory per session falls as sessions grow, so `--idle-probe` reports totals ([Performance](../../../README.md#performance)). The runtime spends CPU right after forced collections, so the idle window starts 2 s later. On macOS the probe runs 900 sessions with `kern.tty.ptmx_max` at 999.

### Tests and probes

- **Confirm a test red against a mutation of the code it covers.** Tests passed without their fix when they waited for a child that exits by itself, drained too early, or compared too little. Revert a mutation by line or unique string, because a revert by pattern changed other lines.
- **A consistent CI failure is deterministic in that environment, not a flake.** Hosted runners have 3 to 4 cores beside dozens of PTY children, so a 50 ms sleep often ends 100 ms later. Reproduce each failure on a desktop under CPU oversubscription before the fix.
- **Read the failure history before chasing one red run.** Collect the failing tests of every failed job (`gh run list --status failure`). Some of them may already be fixed.
- **A hang that does not reproduce gets a failure report, not a longer timeout.** A longer bound only hides the next one. For `SendEof` the wait reports whether the child exited, what it copied, the console's last output, and whether a second EOF ends it.
- **On a build only CI has, measure the OS without MiniPty first.** On Windows Server 2022 a `kernel32.dll` probe showed the handle leak and the stuck console host to be ConPTY's own. The probe must open handles as MiniPty does and end what it starts. Otherwise it misleads, or stalls the next CI step.
- **Bound every background load, run it on dedicated threads, and check that it reaches the window it targets.** Spawners on `Task.Run` blocked thread-pool threads, spawners in lockstep never hit ConPTY's start window, and an unbounded loop accumulated thousands of console processes. Kill such children with `Process.Kill()`, not a tree kill, which opens every process on the machine.
- **A count of loop passes measures the scheduler as well as the loop.** A preempted consumer makes the loop reclaim the reading, and the millisecond check adds passes. Tests leave those passes out, accept either reading path, and do not assert hand-off ratios.
- **Process exit can only be tested from outside the process.** An in-process test stays green when the exit subscription is deleted. The test executable is the host: a module initializer runs the host code synchronously and exits before the test framework starts.
- **A disposed `ManualResetEventSlim` throws from `Wait` even when it is set.** A test that disposed an event its queued work could still wait on ended the test process.
