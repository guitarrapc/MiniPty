# Terminal Backend Specification

Contract of the **MiniPty.Terminal** package. Status: implemented. The package serves **use case 4** in [spec.md](../spec.md): MiniPty as the backend PTY (the node-pty role) behind a frontend terminal, such as xterm.js in a browser or an editor terminal.

## Motivation

The core session ([Core session](core_session.md)) is pull-based. An embedder enumerates `ReadOutputAsync` and awaits `WaitForExitAsync`. Frontend terminals expect the node-pty shape: output pushed to a callback, exit after all output, `pause`/`resume`, and `kill(signal)`.

WebSocket has no backpressure hooks. The xterm.js guidance is an ACK-based watermark protocol in the backend. The server pauses the PTY when unacknowledged bytes exceed a high watermark, and resumes on client ACKs. The package provides both layers: a push facade (`PtyTerminal`) and bridges with that flow control built in.

## Package

| NuGet | Depends on | NativeAOT |
|---|---|---|
| **MiniPty.Terminal** | **MiniPty** only. JSON uses source-generated `System.Text.Json`. | Required, as for core |

## Non-Goals

| ID | Out of scope |
|---|---|
| N1 | Terminal emulation (screen buffer, ANSI parsing, scrollback). The frontend renders. |
| N2 | Output recording and timestamps ([Capture](capture.md)) |
| N3 | Host console attach ([Console](console.md), use case 3) |
| N4 | Remote shell protocols (`ssh`), user identity and authentication, multi-user session management. Per-session bridge bearer authentication is included. |
| N6 | HTTP serving and request authentication. The embedder authenticates the request, checks `Origin` and `Host`, and hands the accepted WebSocket to the bridge ([Embedder Pattern](#embedder-pattern-use-case-4)). |
| N7 | A buffer clear on the in-box Windows ConPTY, which has no clear operation. `PtyTerminal.Clear()` is a safe no-op there. |
| N9 | node-pty `open()` (a PTY pair without a child). Neither VS Code nor any known embedder calls it. |
| N10 | `uid` / `gid` on spawn. Switching identity is security-sensitive and outside a minimal PTY library. |
| N11 | An `encoding` option that decodes output to strings. The library is bytes-first. Frontends decode with an incremental decoder. |
| N12 | node-pty `handleFlowControl` (XON/XOFF interception). VS Code throttles with pause/resume plus ACK credit, which this package provides. |
| N13 | Setting the termios, or reading all of it. The child changes its own line discipline (`stty`, raw mode). A setter would let a host undo MiniPty's correctness defaults, such as `IUTF8` ([pty_crossplatform.md](../references/pty_crossplatform.md)), under a running child. Hosts read the two flags they act on, echo and canonical mode, as `InputMode` ([Session contract](core_session.md#session-contract)). |
| N14 | Signal delivery on Windows, which has no POSIX signals. `Kill(PtySignal)` terminates the child for every signal. For an interrupt, a host writes Ctrl+C (`0x03`) as input, and ConPTY turns it into `CTRL_C_EVENT`. |
| N15 | `ActiveProcessName` on Windows. A console has no foreground process group, and VS Code titles its tabs from its own process-tree lookup. The value stays null. |

## `PtyTerminal` — push facade

```csharp
PtyTerminal.Start(PtyStartInfo startInfo, PtyTerminalOptions options)  // options.Output is required
PtyTerminal.Attach(PtySession session, PtyTerminalOptions options)    // transfers ownership
```

| Member | Contract |
|---|---|
| `Output` handler (option) | `ValueTask handler(ReadOnlyMemory<byte> data, CancellationToken ct)`, called sequentially. The data is valid **only until the returned task completes**. |
| `Completion` | `Task<PtyExitStatus>`. It completes **after every handler call has finished**, as node-pty orders onData before onExit. When a handler throws, the facade kills the child and the task faults with that exception. |
| `Pause()` / `Resume()` | Stop and resume delivery. A pause parks the pump, and backpressure reaches the child ([Backpressure](core_session.md#backpressure)). Nothing is dropped. The in-flight chunk stays valid. |
| `WriteInputAsync` / `SendEof` / `Resize` / `Kill(PtySignal)` | Pass through to the owned session. Callers can call them during output delivery. `Resize` takes optional pixel dimensions. |
| `Kill()` | `SIGHUP` on Unix (the node-pty default). Termination on Windows. Core `PtySession.Kill()` stays forceful. |
| `Clear()` | node-pty `clear()`. On an out-of-band ConPTY it clears the console host's buffer, so the host does not reprint what the frontend discarded. A safe no-op elsewhere. |
| `ProcessId` / `Size` / `ActiveProcessName` / `InputMode` / `HasExited` / `ExitStatus` | Session state. The embedder polls `ActiveProcessName` and `InputMode` (typically every 200 ms on Unix). The library creates no polling task. Both are null on Windows. |
| `DisposeAsync` | Stops the pump, ends a running child as `PtySession.Dispose` does, and releases the PTY. |

Design reasons:

- **The facade owns its session.** Core allows one output consumer. So a caller attaches before any other reader starts, and then stops using the session directly.
- **The handler and the exit are fixed at start, not events.** A .NET event cannot carry async completion, so it cannot give zero-copy delivery with backpressure. A handler attached after start can miss early output. An awaitable `Completion` cannot be subscribed too late.
- **A slow consumer throttles the child at no cost.** The pump advances the core enumerator only after the handler's task completes. This meets the core chunk-lifetime contract, and a slow WebSocket send becomes PTY backpressure with zero copies.

### Failure behavior

| Condition | Behavior |
|---|---|
| Handler throws | The pump stops, the facade kills the child, and `Completion` faults with the exception. |
| `Kill()` during delivery | The facade drains and delivers the remaining output. Then `Completion` resolves. |
| `Kill()` or child exit while paused | `Completion` stays pending until `Resume()` or disposal. Flow control holds the drain by design. |
| Dispose before exit | `Completion` faults with `OperationCanceledException`. The child ends as on `PtySession.Dispose`. |
| `Resize` after exit | A no-op once the transport is closed. Child exit never makes it throw. |
| Member call after dispose | `ObjectDisposedException` |

### Host shutdown

`Kill()` hangs up and does not weaken cleanup. A handler fault uses core's forceful `Kill()`. Disposal ends the child as `PtySession.Dispose` does: on Unix, a kill follows the hang-up after a one-second grace, or at a normal host exit. A host that a crash or an uncanceled signal ends within the grace sends no kill ([Lifecycle](lifecycle.md)).

- A host that holds terminals cancels such a signal, calls `Kill()` on each terminal, and awaits `Completion` with a timeout. It disposes each terminal even when the wait times out, and exits normally. The wait gives a shell time to resend the hang-up to its jobs.
- A host that runs `PtyWebSocketBridge.RunAsync` cancels the token it passed, awaits `RunAsync`, and catches what it throws. It exits normally, so the pending kills go out at exit. On cancellation `RunAsync` hangs up and disposes without a wait for the child's exit.
- `Kill(PtySignal.Kill)` ends such a child at once, but skips the hang-up. A shell killed this way cannot resend it, so a running background job keeps running.
- An exception that escapes `Main` sends no kills.

## `PtyWebSocketBridge` — frontend bridge

```csharp
Task<PtyExitStatus> PtyWebSocketBridge.RunAsync(
    PtyStartInfo startInfo, WebSocket webSocket, PtyBridgeOptions? options = null, CancellationToken cancellationToken = default)
```

The bridge takes the abstract BCL `WebSocket`. So it works with Kestrel, `HttpListener`, `ClientWebSocket`, and `WebSocket.CreateFromStream`, and the library stays dependency-free. `RunAsync` is one-shot: a disconnect hangs up and disposes its child. Reconnect is opt-in ([Persistent WebSocket sessions](#persistent-websocket-sessions)), so existing callers do not leave detached shells by accident.

### Protocol

Binary frames carry data. Text frames carry JSON control messages. PTY bytes never pass through JSON or base64.

| Direction | Frame | Payload | Meaning |
|---|---|---|---|
| server → client | Binary | PTY output | Feed it to `term.write(new Uint8Array(data), ackCallback)`. |
| client → server | Binary | input bytes | Written to the PTY as is. Dropped under `ReadOnly`. |
| client → server | Text | `{"type":"resize","cols":120,"rows":30}` | Resize the PTY. |
| client → server | Text | `{"type":"ack","bytes":131072}` | Credit: the client finished processing N bytes. |
| server → client | Text | `{"type":"exit","exitCode":0,"signal":15}` | The child exited. Always after the final output frame. `signal` is omitted when null. |

- `exitCode` is `PtyExitStatus.NodePtyExitCode`: a signal death reports 0 plus the raw signal. `RunAsync` returns MiniPty's `128 + signal` status.
- The bridge ignores unknown `type` values, for forward compatibility.
- Malformed JSON, or a control message over `MaxControlMessageSize`, closes the socket with `PolicyViolation`. The bridge kills the child and faults `RunAsync` with `InvalidDataException`. A broken client must not hold a shell open.

### Flow control

The server counts unacknowledged bytes. **Why ACK credit, not pause/resume messages:** byte counting is self-clocking, so a lost resume message cannot deadlock the stream.

| Option | Default | Role |
|---|---|---|
| `HighWatermark` | 384 KiB | Pause delivery at or above this count. Keep it below 500 KB (xterm.js buffer guidance). |
| `LowWatermark` | 128 KiB (2^17) | Resume at or below this count. `0` waits for an ACK of all bytes. The default matches the recommended client ACK chunk. |
| `ReceiveBufferSize` | 16 KiB | Receive buffer for client input and control messages |
| `MaxControlMessageSize` | 4 KiB | Upper bound of a control message |
| `SendExitMessage` | `true` | Send the `exit` message. |
| `CloseTimeout` | 5 s | Upper bound of close handshakes with dead clients |
| `ReadOnly` | `false` | Drop client input ([Read-only bridges](#read-only-bridges)). |

- The client ACKs the binary payload bytes that its `term.write` callbacks have completed. Both sides must count the same metric, or the stream stalls (xterm.js guide).
- The bridge counts a frame before it sends it ([Lessons Learned](#lessons-learned)).
- A pause takes effect before the next chunk, not within one. So the count can pass `HighWatermark` by one chunk, and a chunk can hold the session's whole output buffer (16 KiB).
- The count saturates at `long.MaxValue`, which is a valid `HighWatermark`. A wrapped count would bypass flow control.

### Read-only bridges

`ReadOnly` shows a program to a client that must not type into it. All three bridges honor it. On `PtyWebSocketSessionManager` it applies to every session, so a host that serves both kinds uses one manager for each.

| From the client | With `ReadOnly` |
|---|---|
| Input (binary WebSocket frame, stdio `Input` frame) | Read and dropped |
| `resize`, `ack`, unknown control types | Handled as usual |
| Malformed or oversize control message | `PolicyViolation` close, as usual |
| Close | As usual: ends the child on the one-shot bridges, detaches on the manager |

- **The bridge drops input. It does not refuse it.** A terminal emulator sends some input without a keystroke, such as focus and mouse reports. A bridge that closed on input would end sessions that nobody typed into. Frames behind dropped input are still handled in order.
- **The frontend's answers to the child's queries are input too.** A child that asks for the cursor position or the device attributes gets no answer, and waits until its own timeout. The in-box ConPTY answers those queries itself. Unix and the out-of-band ConPTY forward them to the frontend ([Out-of-band ConPTY](core_session.md#out-of-band-conpty)).
- **A start that inherits the cursor is refused.** `RunAsync` and `CreateSession` throw `ArgumentException` before they start a child. ConPTY holds such a child until the frontend answers its cursor position query, which the bridge would drop. On the in-box ConPTY this wait has no limit ([Inherited cursor](core_session.md#inherited-cursor)). The refusal holds on every platform, although Unix ignores `InheritCursor`, so a host finds the mistake on the first platform it runs on.
- **Resize still works.** A resize makes the child redraw. It cannot make the child run anything.
- **It is not access control.** The host still authenticates the connection. A read-only client sees everything the child prints. On the one-shot bridges, its close ends the child.
- The frontend should take no keystrokes either (xterm.js `disableStdin`), so the user sees that typing does nothing.

### Output frames

`PtyWebSocketBridge` and `PtyStdioBridge` send one frame per chunk they take from the session. The persistent-session bridge copies each chunk into its replay buffer, and each frame carries what arrived since the last send, up to `MaxOutputFrameSize`. All three bridges take chunks by these rules, which join output that arrives in a burst:

| State | Rule |
|---|---|
| Outside a burst | Take each chunk as soon as it is read, such as a keystroke echo or the first output after a pause. |
| Burst start | 4 KiB, or four chunks of any size, taken within 1 ms |
| In a burst | Take the next chunk once 8 KiB is unread, or once the wait's deadline (1 ms after the ask) is served. With 8 KiB already unread, do not wait. End of output and disposal end a wait at once. |
| Burst continues | Output completes the wait before its deadline, or the deadline finds output unread, however little. |
| Burst ends | The deadline finds nothing, and output completes the wait later. That output goes out as it arrives. It does not count toward the next burst, because it piled up over the whole wait. Exception: the burst continues if that output amounts to 2 KiB or more per millisecond since the ask, half the start rate. This covers a flood whose deadline a late tick missed. |

- A keystroke echo never comes near the start limits. One 4 KiB chunk starts a burst, so the tail of a large repaint or paste waits. Four small chunks start one too. So the bridge joins a stream of short lines that the terminal hands over one at a time. It also joins output right after a run of small writes read one by one, such as a progress line redrawn in steps.
- Writes that the terminal hands over at once are one chunk, as a prompt written in pieces usually is. A stream slower than four reads a millisecond goes out read by read, for example 100-byte lines at 0.2 MB/s.
- A process-wide tick serves deadlines about every millisecond, so a wait lasts up to about 2 ms. .NET timers fire only every 15.6 ms on Windows and every 4 ms under a 250 Hz Linux kernel. So Windows ticks on a high-resolution waitable timer with a thread of its own, and Unix on the I/O loop's wait.
- Only the bridge's reader waits. The session still publishes each read as it completes. A host's own `PtyTerminal` gets chunks as `ReadOutputAsync` hands them out: joined by these rules on Windows ([Backpressure](core_session.md#backpressure)), read by read on Unix.

Why:

- **A frame per read costs too much.** A macOS read returns at most 1 KiB, so a flood sent read by read woke the bridge once per KiB and ran about 12% slower. Other platforms took more frames too, and short-line streams many more. Each frame costs both ends of the socket, and the browser one event.
- **Joining means waiting, and the bridge pays per frame.** Before the next write, nothing tells a flood that goes on from one that has ended. So joining trades latency for frames, and the bridge makes that trade, not every consumer of the session. On Windows `ReadOutputAsync` joins for every consumer, because each ConPTY piece of about 256 B costs a thread-pool wake ([core lessons](core_session.md#lessons-learned)).
- **A deadline with unread output keeps the burst.** At 1 MB/s a deadline of 1–2 ms finds only 1–2 KiB. With the start rule alone, such a stream would leave its burst at every deadline.
- **The wait is bounded, so there is no host option.** An echo right after small writes, or a repaint's tail, waits up to about 2 ms. An echo after idle, after a large tail, or after writes handed over at once does not wait. On Windows, ConPTY delays an echo right after output by about 8 ms either way.
- **Cost.** Only a bridge's session allocates a coalescing reader, once. In a burst the bridge wakes at 8 KiB unread, at the deadline, or at end of output, not once per read. While any bridge waits, the tick wakes once per millisecond. The Windows tick thread stays 30 s after the last burst. Unix uses the loop that already reads every session.

### Close and failure behavior

| Condition | Behavior |
|---|---|
| Child exits | Drain → final output frame → `exit` message → `NormalClosure` (bounded by `CloseTimeout`) → dispose → return the status |
| Client closes the socket | Kill the child → drain and discard output → close response → return the killed status |
| The child outlasts that kill (Unix: it ignores the hang-up) | Wait up to twice `CloseTimeout` → dispose, which still ends the child → `TimeoutException` |
| Protocol violation | `PolicyViolation` close → kill → `InvalidDataException` |
| Socket send failure | The pump's handler fault kills the child (`Kill()`) → the socket exception propagates from `RunAsync` |
| Cancellation | Kill → dispose → `OperationCanceledException` |
| Invalid options or null arguments | `ArgumentOutOfRangeException` or `ArgumentNullException` before spawn |

Hosts stop `RunAsync` with its token. The bridge notices a closed or aborted socket only at its next read from the socket or send to it. While it waits to write input to a child that does not read its input, it reads no frames. So a host passes a token that is also canceled when the connection ends, such as ASP.NET Core's `HttpContext.RequestAborted`.

## Persistent WebSocket sessions

`PtyWebSocketSessionManager` owns a bounded set of authenticated PTY sessions, independent of the WebSocket lifetimes:

```csharp
await using var manager = new PtyWebSocketSessionManager(options);
var credentials = manager.CreateSession(startInfo);
PtyExitStatus? status = await manager.ConnectAsync(
    credentials.SessionId, credentials.AuthenticationToken, acknowledgedOffset, webSocket, cancellationToken);
```

| Concern | Rule |
|---|---|
| Credentials | `CreateSession` returns an opaque `Guid` and a random 256-bit bearer token. |
| Token | Returned once, compared in fixed time, and zeroed when the session is destroyed. It must not go into a log or a URL. A host gets it through an authenticated control channel and passes it directly to `ConnectAsync`. |
| Attach | Only one WebSocket may attach to a session. |
| Disconnect | `ConnectAsync` returns null. The PTY keeps running. |
| Expiry | The manager kills and removes a session that stays detached for `DetachedSessionTimeout`. A connected session does not expire. |
| Bounds | `MaxSessions` bounds the processes and memory the manager owns. |
| Teardown | `TerminateAsync` ends a session after authentication. Disposing the manager ends every remaining session. |

### Replay protocol

Persistent output uses absolute byte offsets. **Why:** a disconnect can race the final socket write, and byte-count credit cannot tell "rendered but ACK lost" from "never received". Before each binary output frame, the server sends:

```json
{"type":"output","offset":0,"bytes":4096}
```

After the frontend has processed those bytes, it sends the absolute next offset:

```json
{"type":"ack","offset":4096}
```

- The frontend persists its latest acknowledged offset and passes it to the next `ConnectAsync`. The manager replays from that offset, so no output is missing and none renders twice.
- The manager rejects an offset outside the retained range, and never corrupts the stream silently.
- Input and resize messages keep the `PtyWebSocketBridge` shapes.
- Each session has one fixed `ReplayBufferSize` allocation. Output continues while detached until the buffer fills. Then backpressure reaches the PTY. No bytes are dropped, and memory does not grow.
- A full buffer takes more output only when ACKs free room for one `MaxOutputFrameSize`, or for all of a smaller chunk. **Why:** a buffer that resumed with whatever one ACK freed sent a slow client ever smaller frames.
- `MaxOutputFrameSize` controls the frame size. Persistent sessions use the replay capacity, not the `PtyBridgeOptions` watermarks.

## `PtyStdioBridge` — helper-process bridge

`PtyStdioBridge.RunAsync` has the raw data, resize, ACK, and exit semantics of the WebSocket bridge, over a readable and a writable stream. A VS Code extension can host a NativeAOT helper with it, without HTTP, WebSocket, JSON-wrapped data, or base64.

| Field | Size | Value |
|---|---|---|
| Type | 1 byte | `1` output, `2` input, `3` control |
| Length | 4 bytes | Payload length, little-endian unsigned 32-bit |
| Payload | Length bytes | Raw bytes. Control payloads are the UTF-8 JSON of the WebSocket bridge. |

- All output goes out before the exit control frame. The ACK watermarks apply as on the WebSocket bridge.
- The helper uses stdout only for frames, and writes diagnostics to stderr. One stray text write makes the length stream unrecoverable.

Samples: [VsCodeTerminalHelper.cs](../../../samples/SingleFiles/VsCodeTerminalHelper.cs), the runnable [VsCodeExtension](../../../samples/VsCodeExtension), and its long-lived [VsCodePersistentBridge.cs](../../../samples/SingleFiles/VsCodePersistentBridge.cs). Background: [VS Code Pseudoterminal reference](../references/vscode_pseudoterminal.md).

## VS Code integration pattern

VS Code cannot swap its internal node-pty, and the extension host cannot P/Invoke. So the integration is a **`vscode.Pseudoterminal` extension** that bridges to a MiniPty helper process over WebSocket or stdio frames:

| Pseudoterminal side | Bridge side |
|---|---|
| `handleInput(data: string)` | UTF-8 encode → input frame |
| `onDidWrite.fire(string)` | Decode output frames with an **incremental `TextDecoder`**. A chunk can split a UTF-8 sequence, so per-chunk decoding corrupts output. |
| `setDimensions({columns, rows})` | `resize` message. The dimensions can be `undefined` until the panel is visible, so skip them until the first real value. |
| `onDidClose.fire(exitCode)` | On `exit`, flush pending `onDidWrite` first. VS Code buffers PTY output on a short timer, so a close right after the last write can drop tail output. |
| Text written before the shell starts (`initialText`) | Start with `PtyStartInfo.InheritCursor = true`, as VS Code does, or Windows ConPTY clears it. xterm.js answers the cursor position query as input, so the answer reaches the helper like keystrokes ([Inherited cursor](core_session.md#inherited-cursor)). |

`onDidWrite` has no flow-control hook. So the ACK side should live in the extension's transport client. It counts the bytes it hands to `onDidWrite` and ACKs them, which keeps the server watermarks meaningful.

## Embedder Pattern (Use Case 4)

Browser (xterm.js) host flow. [WebTerminal.cs](../../../samples/SingleFiles/WebTerminal.cs) is the complete version.

1. Authenticate the request and check its `Origin` and `Host` (below). Then accept the WebSocket and call `await PtyWebSocketBridge.RunAsync(shellStartInfo, webSocket, cancellationToken: ct)`.
2. Client: send `term.onData` data as binary frames. Pass each binary frame to `term.write(bytes, ackCallback)`. ACK every 2^17 processed bytes. Send `resize` on `term.onResize`.
3. Clipboard keys: xterm.js sends Ctrl+V and Ctrl+C to the program, and cancels the browser's paste and copy. A `term.attachCustomKeyEventHandler` that returns `false` for Ctrl+V, and for Ctrl+C while `term.hasSelection()`, leaves those keys to the browser. The paste then reaches the program through `onData`, wrapped for bracketed paste when the program asked for it.

The bridge authenticates nothing. Whoever holds the socket types into the child. A loopback-only listener does not protect a browser-facing endpoint, so the host makes three checks:

| Check | What it refuses |
|---|---|
| `Origin`, when present, is the server's own origin | Other sites' pages. A browser lets a page open a WebSocket to any host, `localhost` included, and leaves this check to the server. A non-browser client sends no `Origin`. |
| `Host` is the server's own loopback name and port | DNS rebinding: a page that points its own domain at 127.0.0.1. It is same-origin with itself, so it passes the `Origin` check. |
| The request carries a per-run secret | Other local users and non-browser clients, which can reach a loopback port and forge any header |

- ASP.NET Core's `WebSocketOptions.AllowedOrigins` is not enough alone. It lets a request without `Origin` through, and it cannot express "this request's own host and port".
- The browser samples print an address whose fragment carries a 256-bit per-run token. Browsers never send a URL fragment to the server. The page sends the token as the WebSocket subprotocol `minipty-token.<hex>`, not in the URL, so request logs do not record it.
- A browser fails a handshake whose answer names none of the offered subprotocols, so the server answers with `minipty`.
- `PtyWebSocketSessionManager` hosts carry their per-session token the same way ([VsCodePersistentBridge.cs](../../../samples/SingleFiles/VsCodePersistentBridge.cs)).

Other transports, such as SignalR, use `PtyTerminal` directly.

### Shells in a PTY host of their own

A web server that is redeployed while shells run, or whose secrets the shells' users must not reach, keeps the shells out of its process. A PTY host process owns them with `PtyWebSocketSessionManager`. The web server only signs users in and relays each page's WebSocket to it ([WebTerminalPtyHost.cs](../../../samples/SingleFiles/WebTerminalPtyHost.cs)). VS Code runs node-pty in a pty host process for the same reasons. `PtyStdioBridge` does not fit: its session ends with its stream, so a web server restart would end the shell.

| Concern | Rule |
|---|---|
| Restart | The web server keeps no session state. The page holds its session id, token, and next output offset, and reconnects with them. A web server restart loses nothing while the server is back within `DetachedSessionTimeout`. A PTY host restart ends every shell. |
| Privilege | The PTY host runs as the shells' account or in their container, and the shells inherit its environment. The web server parses untrusted HTTP and runs as another account. The two meet at a Unix domain socket in a directory only they can enter, not at a port, because whoever can open the socket can start shells. |
| Relay | Frames pass unchanged, one fragment at a time, close codes included. The web server must not ACK output itself. Only the page's ACKs start the replay exactly after what the page has, and keep a slow page's backpressure on the shell. |
| Reconnect | A page that reconnects at once can reach the PTY host while it still holds the old connection. The PTY host refuses that as already connected, and the page retries it as a dropped connection. Invalid credentials, or an offset the replay buffer no longer holds, mean the session is gone for that page. |
| Reload | A reloaded page starts a new shell. The replay holds unacknowledged bytes, not a screen (N1). The old shell ends after `DetachedSessionTimeout`. |

## Lessons Learned

- **Await the output pump before you dispose the session.** A dispose right after the cancel of an active `ReadOutputAsync` races the buffer teardown (a `ManualResetValueTaskSourceCore` double signal). Session expiry also forces the child to exit and frees a producer blocked on replay capacity first.
- **The pump's wait for exit after end of output observes the pump token.** On Linux, output ends when the child closes the terminal and keeps running. A wait that ignored the token held `DisposeAsync`, so a child that ignores `SIGHUP` was never killed. macOS does not end output there, so its tests pass without the fix.
- **Bound WebSocket waits with `CloseTimeout`, then abort. Do not rely on cancellation.** Some `ManagedWebSocket` waits do not observe cancellation promptly, so a client that stops reading can park the pump out of reach of `Kill()`. A cancel of a running `ReceiveAsync` after the close frame can abort the socket and discard queued frames, especially under NativeAOT timing. So the server waits for the peer's close reply, and aborts only when `CloseTimeout` expires.
- **A WebSocket allows one outstanding send, and a close frame is a send.** The output pump, the exit message, and a `PolicyViolation` close share one send lock that covers a whole fragmented message. Test clients need the same discipline for ACKs and input.
- **A client close does not discard server frames already in transit.** Clients and tests drain the frames ordered before the server's close response.
- **Count unacknowledged bytes before the send, not after it.** A client can ACK a frame before the server's send of it returns. Counted after the send, that ACK took the count below zero, which clamps at zero, so the ACK was lost. A frame above `HighWatermark` then paused delivery until the client gave up.
- **An echo typed during a flood comes back as fast as the client works through the unacknowledged window, not at the coalescing bound.** A client slower than the flood holds output at `HighWatermark`, so an echo waits for about 384 KiB at the client's rate. A lower `HighWatermark` shortens that wait at the cost of more pauses. macOS and FreeBSD terminals drop some echoes in a flood, with or without the bridge ([platform lessons](platform_support.md#lessons-learned)).
- **Judge the burst rules on the traffic the bridges serve, not on one flood.** One flood fills 8 KiB before nearly every deadline, so it almost never tests the late-wait rules. Measure concurrent floods, a bursty real command such as `ls -lR`, steady 1–8 MB/s streams, and short lines with [BridgeTraffic.cs](../../../samples/SingleFiles/BridgeTraffic.cs).
- **A frame-size test needs a flood, and a slow or loaded host does not give one.** On macOS a read returns at most 1 KiB, so a slow host sends much of a flood read by read, as the burst rules specify. So frame-size tests skip when output came slower than the burst start rate (4 KiB per millisecond), and they run alone.
- **Measure a session's host cost from outside the host, with thread-pool workers counted apart.** A burst of WebSocket connections injects pool workers that retire later ([WebTerminalScale.cs](../../../samples/SingleFiles/WebTerminalScale.cs)).
- **Synchronize protocol tests on an observed child-ready frame, not on a delay.** A test that shows input did not arrive also runs the same child writable, to prove that input reaches the child before it ends.
- **Do not assume that the child sent nothing.** On Windows, ConPTY writes 16 bytes of startup sequences (`ESC[?9001h ESC[?1004h`) before the child writes anything. A test of an invalid ACK uses an offset that no output can reach.
- **ConPTY line submission needs CR.** A `\n` echoes but never completes a `cmd.exe` `set /p` read. Cross-platform clients should send `\r`, as xterm.js `onData` does.
- **ConPTY turns an upper-case letter in VT input into a key event with Shift down.** `choice` ignored such a `K`, but took `k`. Tests that type into a program that reads key events send lower case.
- **A `TerminateProcess` kill is fire-and-forget.** `HasExited` can lag `Completion` by a scheduler tick.

## Related Documents

- [spec.md](../spec.md): use cases and package map
- [core_session.md](core_session.md): `ReadOutputAsync` buffering, chunk lifetime, backpressure
- [lifecycle.md](lifecycle.md): exit, kill, and disposal semantics that the facade builds on
