# Lifecycle Specification

How a MiniPty session starts, runs, ends, and fails: cancellation, timeouts, EOF, drain, kill, disposal, and descendants.

## Mental Model

MiniPty separates **what to start**, **how to start it on this OS**, and **how to manage the live session**. Public callers use the first and third layers only.

```mermaid
flowchart TB
    subgraph launch["Launch (synchronous, no wait)"]
        SI["PtyStartInfo<br/>declarative options"]
        PS["Pty.Start<br/>validate OS, select backend, wrap session"]
        SI --> PS
    end

    subgraph platform["Platform execution (internal)"]
        WB["WindowsPtyBackend.Start"]
        UB["UnixPtyBackend.Start"]
        PS --> WB
        PS --> UB
        WB --> BE["IPtyBackend<br/>PTY handles + child process"]
        UB --> BE
    end

    subgraph runtime["Runtime session (PtySession)"]
        BE --> SESS["PtySession<br/>I/O, resize, exit, drain, dispose"]
    end
```

| Layer | Type | Responsibility |
|---|---|---|
| `PtyStartInfo` | Public data | What to start. No orchestration. |
| `Pty.Start` | Public entry | Checks arguments and OS support, selects the backend, returns a `PtySession`. Does not wait for exit. |
| `WindowsPtyBackend` / `UnixPtyBackend` | Internal | Platform spawn, handle ownership, platform EOF and resize. |
| `IPtyBackend` | Internal contract | Thin runtime boundary to the platform. Not a launch or plugin abstraction. |
| `IPtyOutputDriver` | Internal contract | Waits for reads and hands the bytes to the session's output pump. Only the pump decides about the buffer, its consumer, and end of output. |
| `PtySession` | Public session | The live session. Does not know how the child was spawned. |

## Session Flow

A session moves from spawn through active I/O to teardown. EOF, drain, and cancellation details depend on the platform and the API (sections below).

```mermaid
stateDiagram-v2
    [*] --> Spawned: Pty.Start
    Spawned --> Active: child running

    state Active {
        [*] --> Idle
        Idle --> Reading: ReadOutputAsync / Output / CompleteAsync
        Reading --> Idle: reader ends or cancels
        Idle --> Writing: WriteInputAsync / SendEof
        Writing --> Idle
        Idle --> Waiting: WaitForExitAsync
        Waiting --> Idle: exit or cancel wait
        Idle --> Resizing: Resize
        Resizing --> Idle
    }

    Active --> Exited: child exits or Kill
    Exited --> Draining: output reader still active
    Draining --> Closed: transport EOF / drain complete
    Closed --> Disposed: Dispose / DisposeAsync
    Active --> Disposed: Dispose while running\n(signals child, does not wait)
    Disposed --> [*]
```

A persistent embedder usually keeps **one** output consumer for the whole `Active` phase (`ReadOutputAsync` or raw `Output`). A one-shot caller uses `CompleteAsync` or `PtyCapture.RunAsync` instead ([Output consumer exclusivity](#output-consumer-exclusivity)).

`Dispose` and `DisposeAsync` may run from any state. If the child still runs, disposal ends it and does not wait for its exit ([Drain, kill, and disposal](#drain-kill-and-disposal)).

## Cancellation

| API | On cancellation |
|---|---|
| `WaitForExitAsync` | Waiting stops with `OperationCanceledException`. The child keeps running. |
| `ReadOutputAsync` | Enumeration stops with `OperationCanceledException`. The child keeps running. |
| `WriteInputAsync` | A write that still waits for the terminal stops with `OperationCanceledException`. Bytes already handed to the terminal still reach the child. On Windows these include up to 4 KiB that ConPTY has not read yet. The rest is discarded. The child keeps running. |
| `CompleteAsync` | When `KillOnCancellation` is true, the child is killed and `OperationCanceledException` is thrown. |
| `PtyCapture.RunAsync` | Same as `CompleteAsync`. It uses completion options. |

An embedder can observe cancellation without ending a long-running child. One-shot capture kills on cancellation by default, so a hung child does not leak.

### Concurrent cancellation

Cancellation applies **only to the operation whose token was canceled**. When `ReadOutputAsync` and `WaitForExitAsync` run concurrently, canceling one does not cancel the other and does not kill the child. After a canceled `ReadOutputAsync`, the session may start a new enumeration. After a canceled `WaitForExitAsync`, the session may call it again.

## Timeouts

| API | Timeout behavior |
|---|---|
| `CompleteAsync` / `PtyCapture.RunAsync` | `ExitTimeout`, `OutputDrainGrace`, and `OutputReaderCloseTimeout` from `PtyCompleteOptions` apply. |
| `ReadOutputAsync` | No implicit drain or read timeout. Use the `CancellationToken`. |
| `WaitForExitAsync` | No implicit exit timeout. Use the `CancellationToken`. |

One-shot completion bounds its waits, so a hung child or reader cannot hang a fire-and-forget call. The bounds stop a hung reader without dropping an ordinary slow flush. Persistent streaming expects the embedder to supply cancellation.

## Output consumer exclusivity

A session allows exactly **one** active output consumer. The first consumer keeps exclusivity until its read path ends: completed, canceled, or faulted.

| Active consumer | Throws `InvalidOperationException` |
|---|---|
| `ReadOutputAsync` | A second `ReadOutputAsync`, a raw `Output` read, `CompleteAsync` |
| Raw `Output` read | `ReadOutputAsync`, `CompleteAsync` |

While either consumer is active, `WriteInputAsync`, `SendEof`, `WaitForExitAsync`, `Resize`, `Kill`, and `Dispose` stay allowed.

`CompleteAsync` does not queue behind an active consumer. It fails at once, so read, wait, and completion cannot deadlock inside hidden session queues. Finish or cancel the active read first.

`ReadOutputAsync` and `WaitForExitAsync` may run concurrently without deadlock, data loss, or early transport close. Duplicate `WaitForExitAsync` calls are allowed.

### Host input adapters

Packages such as **MiniPty.Console** ([Console](console.md)) forward host keyboard bytes to `WriteInputAsync`. They **must not** start a second output consumer. An interactive host (use case 3) keeps one embedder-owned `ReadOutputAsync` reader for recording and display. Console handles the host terminal modes and the input forwarding.

## EOF

`SendEof()` signals end of input. It takes effect after every input byte written before it. While earlier input is still queued because the child does not read, the EOF bytes wait behind it.

| Platform | Bytes written | Transport |
|---|---|---|
| Windows | Ctrl+Z + CR (`0x1A`, `0x0D`) to the ConPTY input. When the input does not end with a line terminator, an extra CR comes first to submit the pending line. | The input pipe stays open until the child exits. |
| Unix | EOT (`0x04`, Ctrl+D) to the PTY master. | The master stays open. |

Why MiniPty writes bytes instead of closing the input:

- **Windows:** the console host reports a closed input pipe to its clients as `STATUS_CONTROL_C_EXIT` (0xC000013A), not as EOF. This holds also when nothing was written. Under load, a child that is about to exit by itself loses the race against the close.
- **Unix:** a PTY master cannot be half-closed. Closing it ends both reading and writing.

Limits:

- Both are terminal conventions, not kernel EOF. Unix EOT is reliable for a canonical-mode, shell-wrapped one-shot command. Windows uses the legacy console Ctrl+Z + CR convention. Neither is guaranteed for raw-mode or TUI programs.
- On Unix, one EOT after a partial line delivers the buffered bytes but does not end input. A submitted line or a second EOT may be needed.
- When the slave side is already closed, the EOT write may fail with `EIO` or `EPIPE`. MiniPty treats that as harmless and does not throw.

### ConPTY spawn readiness

EOF staging runs on a per-session 100 ms timer. The timer gives the child time to attach, and it advances whether or not anyone awaits exit. The console host queues Ctrl+Z + CR for the child even before the child attaches, so the first tick is enough, also with no bytes written. `WriteInputAsync`, `Resize`, and an empty-input `SendEof` right after `Pty.Start` do not cause a spurious child failure such as `STATUS_CONTROL_C_EXIT`. Readiness stays internal. There is no public ready-state API.

## Drain, kill, and disposal

| Behavior | Contract |
|---|---|
| `ReadOutputAsync` / `Output` after exit or `Kill()` | Drains the remaining output, then completes normally ([End of output](#end-of-output)). |
| `WaitForExitAsync` | Observes exit only. It never closes the transport, so a concurrent reader gets output until end of output. |
| `CompleteAsync` after exit | Drains output. The transport closes once output is quiet, at `OutputDrainGrace` after exit at the latest. |
| One-shot output reader close | Waits up to `OutputReaderCloseTimeout`. |
| `Kill()` | Ends the child. Does not release handles. Call `Dispose` afterward. |
| `Kill(PtySignal)` | Unix: sends the mapped native signal. The child can handle or ignore a catchable signal, so exit is not guaranteed. Windows: validates the enum, then terminates the child (node-pty parity). |
| `Dispose` / `DisposeAsync` while the child runs | Ends the child and releases handles. Neither waits for the child to exit. The output reader discards what remains and stops. `DisposeAsync` completes once it has stopped. |
| `Dispose` during operations | In-flight `ReadOutputAsync`, `WaitForExitAsync`, and `WriteInputAsync` fail at once with `ObjectDisposedException`. |
| Repeated or concurrent disposal | Safe from any number of threads. The first call disposes the session. A later `Dispose` returns at once. Every `DisposeAsync` completes once the reader has stopped. Handles and the output buffer are released exactly once. |
| `Kill()` racing `Dispose` | `Kill()` ends the child, throws `ObjectDisposedException`, or returns without a signal. In the last two cases disposal ends the child. |
| `HasExited`, `ExitCode`, `ExitStatus` | Never fail during or after disposal. On Windows a child disposed while running never reports its exit. |

How disposal ends a running child ([Disposal](../references/pty_crossplatform.md#disposal)):

- **Unix:** `SIGHUP`, then `SIGKILL` after a 1 s grace, or at a normal host exit if that comes first. The master stays open until the child is reaped or killed, so the child gets only one hang-up while it runs. Its output is discarded meanwhile. A host that a crash or an uncanceled signal ends within the grace sends no `SIGKILL`, so a child that ignores `SIGHUP` keeps running ([Session contract](core_session.md#session-contract)).
- **Windows:** `TerminateProcess`. Disposal does not wait for the pseudo-console close. That close can wait until ConPTY's final frame fits in the output pipe, and before Windows 11 24H2 until the console host exits.
- **Windows without `ReleasePseudoConsole`:** disposal keeps the in-box host's output pipe open until the host ends, 1 s at most. A host whose write finds the pipe closed can wait forever. This is measured for the write after an [inherited cursor](core_session.md#inherited-cursor) report, and assumed for the writes the host makes as it shuts down. `DisposeAsync` waits for the host too, unless output had already ended. After an end that the post-exit drain forced, the pipe stays open for the whole second.

### End of output

**End of output never waits for an unrelated process.**

- Where the transport stays open after the child exits, the post-exit drain closes it once output has been quiet for 100 ms.
- Where the close does not end output either, output ends after another 100 ms of quiet, on Windows only once the console host has exited or has had nothing to do for 50 ms. This happens on Windows when another process holds ConPTY's output pipe open.
- **Windows: a console host that is busy, held back, or suspended keeps output open.** It may still have the child's last output to write, however long it has been quiet. A descendant that ignores the close and keeps calling the console can keep it busy too. If that lasts for 5 s of quiet after the close, output fails with `TimeoutException` instead of ending as if it were complete.
- **Windows: descendants the child left behind do not delay the end.** The console host waits 5 s for each one that does not handle the close, one after another. It has nothing to write meanwhile, so output ends about 0.3 s after the exit. On an in-box ConPTY without `ReleasePseudoConsole` it ends just over 1 s after the close, because that host sends its last frame during the close.
- Where MiniPty cannot find the host's process, quiet alone ends output, and output that a slow host still holds is lost.
- Output that fills the session's buffer while nobody reads holds back end of output until a consumer reads. That consumer then gets all of it ([Backpressure](core_session.md#backpressure)).
- Output the child left in the terminal at exit is not lost to a consumer that has stopped reading, except in the FreeBSD cases below.

| Platform | When output ends after the child exits |
|---|---|
| Windows, released console host (out-of-band ConPTY, or in-box from Windows 11 24H2) | At once: the host exits with the child and breaks the pipe. A grandchild that keeps the host alive leaves the end to the post-exit drain. |
| Windows, in-box ConPTY before Windows 11 24H2 | Through the post-exit drain. |
| Linux | At once, or through the post-exit drain when a grandchild holds the slave. |
| macOS, FreeBSD | At once: the system revokes the tty when the child exits. Output that a grandchild writes after that is lost. |

Output left in the terminal at exit ([Post-exit drain](../references/pty_crossplatform.md#post-exit-drain)):

- **macOS** discards it 0.6 s after an exit that closed the terminal's last descriptor. The session holds a descriptor of its own, so the child's exit waits until that output is read. A child that exits while its last output is still in the terminal, because the session's buffer is full, finishes exiting only once a consumer reads.
- **FreeBSD** discards it after a second without a read on the master. MiniPty therefore reads it ahead once the child begins to exit. It is still lost in three cases: a grandchild holds the terminal, the host may not see the child in `kern.proc.pid`, or a stop of the reading thread keeps the master unread for that second.

Output that ends before exit:

- **Linux:** output ends when the child closes the terminal and keeps running. The child is not hung up, and its own exit status is reported when it exits.
- **macOS:** never. The child's session keeps the terminal open as its controlling terminal until the child exits.
- **Windows:** never. ConPTY ends output only when the pseudo-console closes, and MiniPty closes it after exit.

## Failure Behavior

| Condition | Behavior |
|---|---|
| Unsupported OS | `PlatformNotSupportedException` from `Pty.Start`. |
| Program not found or not executable, or working directory missing | `Win32Exception` from `Pty.Start`, with the codes below. |
| Spawn, ConPTY, or terminal failure (opening the terminal, starting the child, a Linux child taking the terminal) | OS exception with the error code. The run aborts. The start releases what it created. It kills a child it had already started, and reaps it on Unix, because no exit watcher knows that child yet. |
| Child exits non-zero | Reported as `ExitCode`. MiniPty does not throw for it. |
| Second output consumer | `InvalidOperationException`. |
| Session disposed while output streams | `ObjectDisposedException`. |
| `ExitTimeout` exceeded (one-shot) | `TimeoutException`. |
| Output drain or reader close timeout (one-shot) | `TimeoutException`. |
| Windows console host hung, held back, or kept busy for 5 s after the close | `TimeoutException` from the output consumer, after the output that did arrive. |
| Output past `MaxOutputBytes`, or output that cannot be collected (one-shot) | The child is killed, then `IOException` ([Output limit](completion.md#output-limit)). |

| Platform | Start failure code | Cause |
|---|---|---|
| Windows | `ERROR_FILE_NOT_FOUND` (2) | Program not found. |
| Windows | `ERROR_DIRECTORY` (267) | Working directory missing. |
| Unix | `ENOENT` (2) | Program, working directory, or interpreter missing. |
| Unix | `EACCES` (13) | The file may not be executed. |
| Linux | `ETXTBSY` (26) | The file is open for writing. macOS has no such check. |

- **Windows:** `CreateProcess` fails. A batch file that is not found or cannot be opened fails the same way ([Batch files](core_session.md#batch-files-windows)). So does a program that MiniPty looks up itself and does not find ([Program lookup](core_session.md#program-lookup-windows)).
- **Unix:** the `chdir` and the exec run in the child. The child reports the `errno` before it exits, and the start reaps it ([Start failure report](../references/pty_crossplatform.md#start-failure-report)).
- **Linux under qemu-user emulation:** the report is lost. The start succeeds, and the child exits 127 or 126 ([Linux: clone + execve](../references/pty_crossplatform.md#linux-clone--execve)). A child that exits 127 or 126 by itself has started.

MiniPty does not fall back to pipe redirect when PTY creation fails.

## Descendants

By default MiniPty ends only the child. The terminal decides what disposal, or the child's own exit, does to the processes the child started. With `KillProcessTree`, MiniPty ends the child's whole tree instead, with the limits in [Process tree](core_session.md#process-tree).

| Platform | Descendant ends | Descendant keeps running |
|---|---|---|
| Unix | One in the terminal's foreground process group: the system hangs that group up when the child, the session leader, exits. This includes a `&` command of a shell without job control, such as `sh -c`. A background job of a shell with job control ends when the shell resends the hang-up before it exits. | One that ignores `SIGHUP` (`nohup`), was disowned, or started its own session. A running background job of a job-control shell that exits without resending the hang-up. Examples: a shell ended by `Kill()`, a shell ended by the grace kill before it resends, and an interactive bash that exits by itself (not a login shell with `huponexit` set). |
| Windows | One attached to the pseudo-console. Closing it, at disposal or by the post-exit drain, ends every attached process. | One in a console of its own, or a GUI process. One still starting when the pseudo-console closes: a process attaches during its own startup, after `CreateProcess` returns, and never attaches to a closed one. |

A surviving descendant belongs to the host from then on. It never holds end of output: output ends shortly after the child exits, even while a descendant keeps the terminal open ([End of output](#end-of-output)).

## Baseline guarantees

Every session, on every platform, guarantees:

1. A start that fails leaks no handle or descriptor.
2. A child that exits by itself is reported. Disposing the session then releases every handle and descriptor, and on Unix the child has been reaped.
3. Teardown can be repeated, in any order and from several threads.
4. Output ending before exit, or exit before output is read, breaks neither.
5. Output nobody reads blocks the child instead of growing a buffer (one-shot results excepted).
6. A resize reaches the running child as a notification.
7. What teardown does to descendants is fixed per platform ([Descendants](#descendants)).
8. Start failure, exit, and cancellation behave as documented above on Windows and Unix alike.
9. Handles do not leak across the session. The child inherits none of the host's handles or descriptors. Where Linux refuses `close_range`, as before 5.11, the child inherits none below a bound of at most 65536 ([platform support](platform_support.md#lessons-learned)). The host's other children inherit none of the session's, at any moment of a start. The one exception is ConPTY's own handles inside `CreatePseudoConsole`.

Tests check each guarantee with real children through the public API.

## Lessons Learned

- **A one-shot path that stops collecting output must kill the child.** The completion waits for exit before it drains, and a child whose output nobody reads blocks on a full terminal. Without the kill, the call waits forever and reports no error.
- **Close the transport after output goes quiet, never at exit.** A close at exit truncates bulk ConPTY output, and an exit wait that closes the transport ends a concurrent reader's output early. The post-exit drain ends output that nothing else would end. It does not detect that a command finished.
- **Measure a safeguard's premise on each host it applies to.** One-shot completion waits for the first read before a quiet close, because ConPTY can emit its first frame after a fast child has exited. The in-box host of build 20348 writes nothing for a silent child until the close. There the wait only cost the whole 1 s grace, so an in-box ConPTY before Windows 11 24H2 is closed on quiet without it. The other hosts keep the wait, unmeasured.
- **Count a give-up from the event it waits for, not from the request that starts it.** On an in-box ConPTY without `ReleasePseudoConsole`, the close waits for the console host to exit, and the host writes its last frame as it closes. For a silent child that frame is the only output, and a forced end counted from the close request can end output before it. The quiet period and a completion's close timeout therefore count from when the close is done.
- **Read output from spawn, on a thread the library owns.** A caller-side wait for the reader to start starved the thread pool under parallel load, and could throw cancellation before `KillOnCancellation` ran. A reader queued to the thread pool could start too late for a fast child ([Output pump](../references/pty_crossplatform.md#output-pump)).
- **Admit disposal once, and keep each handle alive while any thread uses it.** Hosts and library threads race disposal. Windows gives a released handle's value to the next object the process opens, so a raw handle used after disposal made a session report another child's exit code.
- **Disposal records itself before it ends the child.** Otherwise a child that disposal ends at once can be recorded as exited first. Exit waits then report its status, such as 129 for `SIGHUP`, instead of `ObjectDisposedException`.
- **Keep the master open until the hung-up child is reaped or killed.** bash saves its history before it resends the hang-up to its jobs. A close of the master during that save signals bash a second time and ends it before it reaches its jobs, so a background job keeps running.
- **MiniPty registers no signal handlers.** Rejected alternative: library handlers that send the pending kills when the host ends by a signal it does not cancel. With a busy or exhausted thread pool, they delayed the host's exit by seconds or made it abort. They ran before the host's earlier handlers, so they could not know whether the host cancels the signal. A failed first registration disabled the host's own handlers. The gap stays documented ([Session contract](core_session.md#session-contract)).
- **A close that waits for its console host runs on a native thread of its own.** Before build 26100 the in-box close waits until the host exits, so on the thread pool each close holds a pool thread. A managed thread keeps its handle and two events until a garbage collection, which a leak check counts as a leak.
- **ConPTY can drop a process's output when another process on the same console writes at the same moment.** A byte copy of the output pipe showed that ConPTY never emitted the lost text, so this is not output MiniPty loses. Tests that look for text therefore keep one writer per console.
- **ConPTY drains slowly under CPU contention.** A test that drains through ConPTY within a timeout writes only what its check needs. A test that spins threads to race runs alone, and its spin yields the time slice.
- **Tests synchronize on what a process reports, never on a delay.** A kill test's child writes a readiness marker and blocks on stdin. A descendant reports its pid only once it is ready, on Windows once `GetConsoleProcessList` lists it. A test that reads only after exit waits for exit and the close, not for end of output.
- **Time a wait by its completion, not by the resumption of its `await`.** A loaded thread pool decides when the resumption runs.
- **A handle count shows a leak only after it settles, and only when two batches grow.** On Windows the count stays high for about a second after a burst of starts. One-time work in the process, such as a telemetry upload, can grow one batch, but a leak grows every batch.
