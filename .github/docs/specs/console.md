# Console Input Specification

Contract for the **MiniPty.Console** package (implemented). It serves use case 3 in [spec.md](../spec.md). A human operates an interactive program (for example vim) on the host terminal. An embedder records or observes the PTY byte stream through **MiniPty** core APIs.

## Motivation

The PTY transport ([Core session](core_session.md)) moves bytes between parent and child. It does not configure the host terminal or read the user's keyboard.

Interactive recording hosts (for example [scenetake](https://github.com/guitarrapc/scenetake)) need a human to type into a real TUI. The embedder must stay the sole PTY output consumer ([Lifecycle](lifecycle.md#output-consumer-exclusivity)). **MiniPty.Console** connects the host keyboard to PTY input and sets the host terminal modes. It never reads PTY output. The embedder displays and records that output, typically with `ReadOutputAsync` and a copy to host stdout.

## Package

NuGet package **MiniPty.Console**. It depends on **MiniPty** only. NativeAOT is required, as for core.

## Non-Goals

| ID | Out of scope |
|---|---|
| N1 | Reading PTY output (`ReadOutputAsync`, raw `Output`, `CompleteAsync`) |
| N2 | Writing PTY output to the host display |
| N3 | Cast files, timestamped recording, `MiniPty.Capture` orchestration |
| N4 | Terminal emulation (screen buffer, ANSI parsing, scrollback) |
| N5 | Editor terminal integration (**MiniPty.Terminal**, [terminal.md](terminal.md)) |
| N6 | Starting the child (`Pty.Start` stays in core) |
| N7 | Generating or interpreting bracketed-paste sequences |

## Entry Point

```csharp
PtyConsoleInputHandle PtyConsoleInput.Attach(PtySession session)
PtyConsoleInputHandle PtyConsoleInput.Attach(PtySession session, PtyConsoleAttachOptions options)
```

| Option | Default | Role |
|---|---|---|
| `SyncHostSize` | `true` | Match the host terminal size on attach and follow host resizes. `false` keeps the size from `Pty.Start`, for example to record at a fixed geometry. |
| `InputObserver` | `null` | Receives timestamped host-to-PTY input bytes ([Input observer](#input-observer)). |
| `TimeProvider` | `TimeProvider.System` | Clock for observer elapsed times. Required only when `InputObserver` is set. |

The returned `PtyConsoleInputHandle` (the handle) implements `IDisposable`. `Dispose` stops the attach and restores the host terminal. `PumpInputUntil(CancellationToken)` blocks until the token is canceled and does not read input itself. `PumpInputOnce(CancellationToken)` is a no-op in v1 (reserved).

### Input observer

**MiniPty.Console** calls `OnForwardedInput` immediately before it writes each host stdin read to `PtySession.Input`.

| Item | Contract |
|---|---|
| Payload | Raw bytes, the same slice that goes to the PTY. No UTF-8 decoding. |
| `elapsed` | Time since attach started, from `TimeProvider` |
| Thread | The input pump thread (on Windows, the dedicated input thread) |
| No observer | A null check only. Forwarding allocates the same as a direct `PtySession.Input.Write`. |
| Embedder writes | Not observed |

**MiniPty.Console** does not record cast files, normalize typing, or interpret keys. Embedders correlate observer timestamps with PTY output chunks. Observers may receive passwords and other sensitive keystrokes, and embedders must handle them accordingly.

## Attach Contract

### Preconditions

| Rule | Behavior |
|---|---|
| Session state | `Attach` is valid after `Pty.Start` and before `PtySession` disposal. |
| Host TTY | `Attach` throws if host stdin or host stdout is not a terminal. Piped or redirected hosts are not supported. |
| One attach per session | A second `Attach` on the same session throws `InvalidOperationException`. |
| Other sessions | Not rejected, but the host terminal is process-wide ([Failure Behavior](#failure-behavior)). |

### Host terminal modes

`Attach` saves the host terminal state and configures it for TUI passthrough. `Dispose` restores the saved state.

| Target | While attached |
|---|---|
| Host stdin | Raw bytes, no line discipline |
| Host stdout | PTY output bytes, VT sequences included, pass with no host-side line editing or translation. LF is not mapped to CR LF (Unix: `OPOST` off). |
| Windows stdout | VT processing and `DISABLE_NEWLINE_AUTO_RETURN`. ConPTY moves the cursor down with a bare LF and expects the column to stay. Without the mode, the console also returns to column 1. |
| Windows input code page | UTF-8 (65001). `ReadFile` converts console input to this code page. |

On Windows, the output code page stays the embedder's responsibility, because **MiniPty.Console** does not write output. A legacy output code page can corrupt UTF-8 output such as Japanese text. Configuring host stdout does not make **MiniPty.Console** a PTY output consumer.

### Input pump

`Attach` starts an internal background pump that forwards host stdin bytes to the PTY input. The contract is the same on all platforms. Embedders do not read host stdin. They call `PumpInputUntil` only to block until session exit or another cancel signal.

- No UTF-8 decoding, `Console.ReadKey`, or line buffering. Keys and paste arrive as the host terminal delivers them, often as escape sequences.
- On Windows, host terminal setup and VT stdin reads must run on the same thread. A dedicated input thread does both, so embedders are not tied to the thread that called `Attach`. Microsoft does not document this rule, but setup and reads on different threads broke physical keyboard input ([Thread constraint](../references/windows_console_input.md#thread-constraint)).
- On Windows the pump reads only through VT `ReadFile`. The console encodes its negotiated mouse protocol, so the host needs no mouse parser.

Rejected designs:

- An embedder-thread `PumpInputOnce` loop. It was asymmetric with Unix and burdened every host.
- `AttachThreadInput` with setup and reads on different threads. It did not fix VT input.
- VT-free `ReadConsoleInput` only (legacy hosts).
- An overlapped `CONIN$` reopen. The dedicated thread made it unnecessary.
- A `ReadConsoleInput` or native-record fallback beside `ReadFile`. It can consume queued mouse records or part of a VT report, and that input is lost.

### Resize

When `SyncHostSize` is `true`, `Attach` calls `PtySession.Resize` once to match the host terminal. While attached, **MiniPty.Console** calls `Resize` again when the host columns or rows change. Pixel dimensions are not part of v1.

### Concurrent core operations

While attached, `ReadOutputAsync`, `WaitForExitAsync`, `Resize`, `WriteInputAsync`, `SendEof`, `Kill`, and session `Dispose` stay allowed under the [Lifecycle](lifecycle.md#output-consumer-exclusivity) rules. The embedder stays the sole output consumer. Embedder writes follow the core concurrent-write rules. The embedder owns the order between its writes and the forwarded host input.

## Control Characters

Host key chords go to the PTY as bytes. **MiniPty.Console** does not call `Kill()` or `SendEof()` for them.

| Host input | PTY input byte | Notes |
|---|---|---|
| Ctrl+C | `0x03` | The child or the line discipline in the PTY handles SIGINT semantics. |
| Ctrl+D | `0x04` | Not `PtySession.SendEof()`, the parent-initiated EOF contract |
| Ctrl+Z | `0x1A` | |
| Paste | Bytes the host delivers | No bracketed-paste generation or interpretation in v1 |

## Dispose

| Item | Contract |
|---|---|
| Recommended order | Dispose the handle (stop the input pump, restore the host terminal), then the `PtySession`. |
| Session disposed first | Core allows it, but it is discouraged. The host terminal may stay raw and unrestored. |
| Finalizer | Terminal restoration does not rely on one. |

## Platform

The contract is the same on Windows, Linux, macOS, and the experimental FreeBSD backend. Only the backends differ, for example `termios` on Unix and console VT APIs on Windows. [windows_console_input.md](../references/windows_console_input.md) records how the Windows backend reads host stdin.

## Embedder Pattern (Use Case 3)

1. `await using var session = Pty.Start(...)`
2. Write status to stderr before `Attach`. Write no status to stdout or stderr after it. While attached, host stdout does not map LF to CR LF, and on Unix stderr interleaves with raw host stdout.
3. Start the `ReadOutputAsync` pump before `Attach`. On Windows, this keeps the child from blocking on a full ConPTY output pipe during startup.
4. `using var consoleInput = PtyConsoleInput.Attach(session)`
5. Link a `CancellationTokenSource` to `WaitForExitAsync` completion, and call `consoleInput.PumpInputUntil(token)`.
6. Await the output pump and the exit task.
7. On scope exit, `using` disposes `consoleInput` before `await using` disposes `session`.
8. Unix only (optional): after dispose, write `\r\n` to host stdout so the parent shell prompt starts at column 0.

**Windows with `InheritCursor`.** `PtyStartInfo.InheritCursor = true` keeps the host terminal's screen ([Inherited cursor](core_session.md#inherited-cursor)). Then swap steps 3 and 4. `Attach` turns on VT processing for host stdout, and a cursor query written before then gets no answer, so the child waits forever. Attaching first is safe, because ConPTY holds all child output until the answer, so the output pipe cannot fill. [ConsoleAttach.cs](../../../samples/SingleFiles/ConsoleAttach.cs) uses this order.

## Failure Behavior

| Condition | Behavior |
|---|---|
| Host not a TTY | `Attach` throws (for example `InvalidOperationException`). |
| Host terminal configuration fails during `Attach` | `InvalidOperationException`. The session is not left registered as attached. |
| Second attach on the same session | `InvalidOperationException` |
| Two sessions attached at once | Accepted. On Windows, in a real console, disposal in nested order hung. Disposal in start order left the attached modes in place. |
| `PumpInputUntil` with a token that cannot be canceled | No-op |
| Session disposed while attached | In-flight console operations fail per core disposal rules. `Dispose` on the handle stays safe. |
| Unsupported OS | `Pty.Start` throws `PlatformNotSupportedException` before attach matters. |

## Lessons Learned

Windows host stdin lessons (the dispose wake, NativeAOT entry points, `KEY_EVENT_RECORD` layout, console tests) are in [windows_console_input.md](../references/windows_console_input.md).

- **Validate attach on a real TTY, and on Windows with a physical keyboard.** Test hosts usually redirect stdio, so attaching tests return early, and a green `dotnet test` does not prove that they ran. A hang between parallel attaching tests showed only on a real console. Injected input can pass while physical keyboard input fails.
- **The host terminal is process-wide, even across sessions.** With two attaches on Windows disposed in nested order, the first attach's waiting read took the second attach's wake record, so the second dispose never returned. In start order, the later attach restored the modes it had seen, which were the attached modes.
- **Set the input code page in the library, not in a sample.** Under code page 932, `日` arrived as Shift-JIS `93 FA` and reached the UTF-8 PTY unchanged. The TuiDemo host once set it, which hid that the library did not. A nested ConPTY smoke cannot check it, because input after `ESC[?9001h` arrives as win32-input-mode key events that no code page affects ([Input path](../references/windows_console_input.md#input-path)).
- **With `InheritCursor`, a working pump-first start may only win a race.** With host stdout's VT processing off first, a cursor query written before `Attach` got no answer. Pump-first without a delay worked only because `Attach` won the race.
### TUI sample validation lessons

[TuiDemo](../../../samples/TuiDemo) runs a full-screen child in a PTY, and also through an attached console host inside an outer PTY.

- **Test the console host inside an outer ConPTY.** A scenetake recording on Windows puts two ConPTYs in a row. That exposed the missing `DISABLE_NEWLINE_AUTO_RETURN`, which one ConPTY did not show. A second error there is not resolved: after the Charts border drags, some cells land one row and two columns off. Replaying the inner ConPTY's bytes in 4 KiB writes did not reproduce it, so the cause likely depends on where writes split. A recording with scenetake 1.5.0 (2026-12-07) showed no misplaced cells in the frames after the drags, but its last screen was wrong. The autoplay session starts without `InheritCursor`, so the inner ConPTY clears the screen before the TUI starts; scenetake dropped that clear as if it were its own ConPTY's start, and "TUI exited cleanly." landed over the command line. The raw bytes, read through MiniPty alone, do carry the clear. With the clear kept, the last screen shows that line alone, as a Windows terminal does. The README recording is made on Linux, where the PTYs pass bytes through unchanged and the command stays above the line.
- **The input pump needs no key translation.** Under ConPTY the child handled every navigation-key form the smoke sends. Whether ConPTY delivered VT characters or native key records was not determined, and the child decodes both. Under nested ConPTY, arrows can reach a .NET TUI as literal VT characters.
- **Assert the interpreted screen, not raw output.** ConPTY may send only changed cells, and it can add its own repaint operations. Wait until animated cells change, because fixed frames would hide continuous output and would fail on slow runners. The in-box host of build 20348 forwards neither the alternate screen nor the hidden cursor, so the TUI smoke skips it ([Verification](platform_support.md#verification)).

## Related Documents

- [spec.md](../spec.md): use cases and package map
- [core_session.md](core_session.md): session contract, embedder patterns, inherited cursor
- [lifecycle.md](lifecycle.md): output exclusivity, concurrent operations
- [capture.md](capture.md) and [terminal.md](terminal.md): use cases 2 and 4, without console attach
- [windows_console_input.md](../references/windows_console_input.md): Windows host stdin reference
- [scenetake spec_pty.md](https://github.com/guitarrapc/scenetake/blob/main/.github/docs/spec_pty.md): cast integration (scenetake-owned)
