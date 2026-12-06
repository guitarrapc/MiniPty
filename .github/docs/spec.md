# MiniPty Specification

User-facing specification entry point for **MiniPty**, **MiniPty.Capture**, **MiniPty.Console**, and **MiniPty.Terminal** NuGet packages. Detailed contracts are split by behavior area under [specs/](specs/). OS-level implementation notes live in [references/](references/) (for example [pty_crossplatform.md](references/pty_crossplatform.md), [windows_console_input.md](references/windows_console_input.md)).

## Motivation

Many CLI tools and terminal UIs behave differently when stdout is not a TTY: they disable color, skip animations, or refuse to run. A pseudo-terminal gives the child real terminal semantics while the parent reads and writes a byte stream.

MiniPty is a **standalone, NativeAOT-friendly** library. Any .NET program can spawn PTY children with it, without winpty and without a helper process beside each session. Windows needs nothing beyond the OS. Linux and FreeBSD (experimental) need a small native shim. macOS also ships a launcher that replaces itself with the child ([platform_support.md](specs/platform_support.md), [README](../../README.md#native-files)). Timestamped observation lives in **MiniPty.Capture**, so core callers that need only streams and exit codes do not depend on capture types.

## Use Cases

| # | Goal | Primary packages | Specification |
|---|---|---|---|
| **1** | PTY transport (node-pty–equivalent core) | **MiniPty** | [Core session](specs/core_session.md), [Lifecycle](specs/lifecycle.md) |
| **2** | One-shot stdin + timestamped record | **MiniPty.Capture** | [Capture](specs/capture.md) |
| **3** | Interactive host (vim, etc.) — human types on real terminal | **MiniPty** + **MiniPty.Console** | [Console](specs/console.md) (embedder owns `ReadOutputAsync`) |
| **4** | In-editor terminal backend (xterm.js, etc.) | **MiniPty** + **MiniPty.Terminal** | [Terminal](specs/terminal.md) (push facade, WebSocket bridge, flow control) |

Use case 3 recording and cast format remain **scenetake** (or other embedder) responsibilities. **MiniPty.Console** does not record output.

## Package Responsibilities

| Package | Purpose | Depends on |
|---|---|---|
| **MiniPty** | Core PTY transport: spawn, streams, lifecycle | — |
| **MiniPty.Capture** | One-shot run with per-read timestamps (`PtyCapture.RunAsync`) | MiniPty |
| **MiniPty.Console** | Host keyboard → PTY input (`PtyConsoleInput.Attach`) | MiniPty |
| **MiniPty.Terminal** | Frontend terminal backend: push facade, WebSocket bridge, and stdio helper bridge | MiniPty |

```mermaid
flowchart TB
    M["MiniPty"]
    C["MiniPty.Capture"]
    O["MiniPty.Console"]
    T["MiniPty.Terminal"]
    C --> M
    O --> M
    T --> M
```

| You need… | Packages |
|---|---|
| General PTY I/O, `ReadOutputAsync`, `CompleteAsync` | **MiniPty** |
| One-shot command with timestamped output chunks | **MiniPty** + **MiniPty.Capture** |
| Human types on the host terminal (vim, etc.) | **MiniPty** + **MiniPty.Console** (+ your `ReadOutputAsync` for display/record) |
| Backend PTY for xterm.js / editor terminals (push events, flow control, WebSocket) | **MiniPty** + **MiniPty.Terminal** |

**MiniPty.Capture**, **MiniPty.Console**, and **MiniPty.Terminal** are optional add-ons. Each depends on core only. Console does not read PTY output. Terminal is the only reader of its session's output.

MiniPty.Capture and MiniPty.Terminal use MiniPty's internals but declare MiniPty with a lower bound only. This is deliberate: the packages are released together, so they need no exact version pin.

## Implemented Scope

| Goal | Specification |
|---|---|
| Spawn and control a PTY-backed child process | [Core session](specs/core_session.md) |
| Consume persistent bytes-only PTY output | [Core session](specs/core_session.md), [Lifecycle](specs/lifecycle.md) |
| Run a one-shot command with optional stdin and drained output | [Completion](specs/completion.md) |
| Observe one-shot output with per-read timestamps | [Capture](specs/capture.md) |
| Convert PTY text into host-readable output | [Display text](specs/display_text.md) |
| Understand architecture, session flow, cancellation, EOF, drain, and disposal | [Lifecycle](specs/lifecycle.md) |
| Understand supported OS targets and public platform guarantees | [Platform support](specs/platform_support.md) |
| Persistent transport sample (`ReadOutputAsync` command loop) | [samples/SingleFiles/Interactive.cs](../../samples/SingleFiles/Interactive.cs) |
| Attach host terminal input to an existing `PtySession` (use case 3) | [Console](specs/console.md) |
| Exit status with the Unix termination signal, and `Kill(PtySignal)` | [Core session](specs/core_session.md) |
| Interrupt the child with a written Ctrl+C, also from a Windows host that ignores Ctrl+C | [Core session](specs/core_session.md#ctrlc) |
| Tell whether a Unix child reads a password (`InputMode`: echo and canonical mode) | [Core session](specs/core_session.md#session-contract) |
| Run on the out-of-band ConPTY an application supplies on Windows (`PtyStartInfo.ConPty`, `ConPtyLibrary`), with `Clear()` | [Core session](specs/core_session.md#out-of-band-conpty) |
| What an unanswered `InheritCursor` query looks like on the in-box and out-of-band ConPTY | [Core session](specs/core_session.md#inherited-cursor), [samples/SingleFiles/InheritCursorWait.cs](../../samples/SingleFiles/InheritCursorWait.cs) |
| Backend PTY for frontend terminals: push facade, flow control, WebSocket and stdio bridges (use case 4) | [Terminal](specs/terminal.md) |
| Browser terminal sample (xterm.js over WebSocket) | [samples/SingleFiles/WebTerminal.cs](../../samples/SingleFiles/WebTerminal.cs) |
| Web host serving many sessions: per-session cost dashboard and bench (threads, memory, echo latency, frames per 32 KiB) | [samples/SingleFiles/WebTerminalScale.cs](../../samples/SingleFiles/WebTerminalScale.cs), [Why this engine](references/pty_crossplatform.md#why-this-engine) |
| VS Code helper sample (length-framed stdio) | [samples/SingleFiles/VsCodeTerminalHelper.cs](../../samples/SingleFiles/VsCodeTerminalHelper.cs) |
| Authenticated, expiring WebSocket session reconnect with bounded output replay | [Terminal](specs/terminal.md) |
| Open a read-only terminal over a bridge (`PtyBridgeOptions.ReadOnly`) | [Terminal](specs/terminal.md#read-only-bridges) |
| Real VS Code `Pseudoterminal` and persistent reconnect E2E samples | [samples/VsCodeExtension](../../samples/VsCodeExtension), [samples/SingleFiles/VsCodePersistentBridge.cs](../../samples/SingleFiles/VsCodePersistentBridge.cs) |
| Drive a session from a GUI thread (WinUI, WPF, …) without blocking it, and WinUI 3 and Avalonia host samples | [Core session](specs/core_session.md#gui-hosts), [samples/WinUiTerminal](../../samples/WinUiTerminal), [samples/AvaloniaTerminal](../../samples/AvaloniaTerminal) |

## Out of Scope For The Current Implementation

- Terminal emulation, TUI replay, or faithful screen-buffer rendering
- Cast or asciinema recording. That is the embedder's job, for example scenetake's.
- Shipping or downloading ConPTY binaries: the out-of-band ConPTY is supplied by the application ([Out-of-band ConPTY](specs/core_session.md#out-of-band-conpty)), and `Clear()` is a no-op on the in-box ConPTY, which exposes no clear operation
- Remote shells (`ssh`)
- Spilling capture to disk when memory is exhausted
- Capture tuning such as max chunk size or chunk timestamp modes
- Unix uid/gid spawn and `openpty` without spawning a child
- XON/XOFF interception in core. The frontend bridges use pause/resume and ACK watermarks instead.

Contracts and durable design decisions live in [specs/](specs/). OS-level details and their measurements live in [references/](references/). A spec states WHAT and WHY and keeps lessons learned as short rules. Implementation history stays in git. Completed milestone plans are retired once their WHAT, WHY, and lessons are in the specs.

## Related Documents

- [specs/core_session.md](specs/core_session.md) — `Pty.Start`, `PtySession`, streams, resize, wait, kill, dispose, embedder patterns
- [specs/completion.md](specs/completion.md) — `CompleteAsync`, `PtyCompleteOptions`, `PtyResult`
- [specs/capture.md](specs/capture.md) — `MiniPty.Capture` timestamped observation
- [specs/console.md](specs/console.md) — `MiniPty.Console` host input attach
- [specs/terminal.md](specs/terminal.md) — `MiniPty.Terminal` frontend terminal backend (use case 4)
- [specs/display_text.md](specs/display_text.md) — `PtyOutput.ToDisplayText`
- [specs/lifecycle.md](specs/lifecycle.md) — mental model, session flow, cancellation, EOF, drain, disposal, failure behavior
- [specs/platform_support.md](specs/platform_support.md) — public platform support and verification constraints
- [references/pty_crossplatform.md](references/pty_crossplatform.md) — ConPTY, Unix spawn, EOF staging, interop details
- [references/windows_console_input.md](references/windows_console_input.md) — Windows host stdin path for **MiniPty.Console**
- [references/gui_terminal_samples.md](references/gui_terminal_samples.md) — how the WinUI 3 and Avalonia terminal samples are built, and their lessons
- [README.md](../../README.md) — quick-start examples
- [scenetake spec_pty.md](https://github.com/guitarrapc/scenetake/blob/main/.github/docs/spec_pty.md) — `pty: true` YAML and cast integration (use case 2 today)
