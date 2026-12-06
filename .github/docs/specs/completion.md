# Completion Specification

Contract of `PtySession.CompleteAsync`, `PtyCompleteOptions`, and `PtyResult`.

## `CompleteAsync`

`CompleteAsync` collects the PTY output, optionally writes stdin, waits for child exit, drains the remaining output, and returns a `PtyResult`. MiniPty collects output as it arrives, so the call never blocks the calling thread on output or exit. `Input` is written first, as `WriteInputAsync` writes it ([Caller context](core_session.md#caller-context)).

The API is for one-shot commands. It is not an API for a long-lived interactive session.

## `PtyCompleteOptions`

| Option | Default | Purpose |
|---|---|---|
| `OutputEncoding` | UTF-8 | Decodes PTY bytes to text. |
| `Input` | null | Stdin text. Null leaves stdin open. `""` signals EOF with no bytes. |
| `SendEofAfterInput` | true | Calls `SendEof` after `Input` is written. Ignored when `Input` is null. |
| `ExitTimeout` | null | Maximum wait for child exit. Null waits until exit or cancellation. |
| `OutputDrainGrace` | 1 second | Maximum post-exit drain before MiniPty closes the transport. The transport usually closes earlier, after 100 ms without output ([Drain, kill, and disposal](lifecycle.md#drain-kill-and-disposal)). This sets drain timing only. It does not detect command completion. |
| `OutputReaderCloseTimeout` | 5 seconds | Wait for the output reader after the transport closes. |
| `DecodeOutput` | true | True decodes output as it arrives, so `GetText()` returns a slice without allocation. False stores only `Output`, and `GetText()` decodes on demand. |
| `MaxOutputBytes` | null | Most output bytes to collect. Null means `Array.MaxLength` (just under 2 GiB). A larger value means the same. Zero or less is rejected. Past the limit the child is killed and the call fails ([Output limit](#output-limit)). |
| `KillOnCancellation` | true | Cancellation kills the child when true. |

## Output limit

The result holds the whole output, so memory grows with it. Until the result is built, the run uses about twice the output with `DecodeOutput` off and about six times with it on. The bytes and the text are kept as they arrive, then merged into one array each.

A result holds at most `Array.MaxLength` bytes. `GetTextString()` holds at most about 1G characters and throws `OutOfMemoryException` past that. `GetText()` has no such limit.

The default limit bounds the wait, not the memory. A flood to the default limit uses gigabytes of memory, and on Windows, where ConPTY delivers about 8–12 MiB/s, it takes minutes. Set `MaxOutputBytes` lower for a child whose output the host does not control, or where memory is tight.

| Condition | Behavior |
|---|---|
| Output passes `MaxOutputBytes` (or `Array.MaxLength`) | Collection stops and the buffers are released. The child is killed (its whole job with `KillProcessTree`). The call throws `IOException` that names the limit, once exit is observed. Output exactly at the limit is collected whole. |
| Output passes the limit after the child exited (a descendant's output) | The same, but only `KillProcessTree` has something to kill. The call throws when the post-exit drain ends output, within `OutputDrainGrace` and the close. Without `KillProcessTree` the descendant runs until the session is disposed. |
| Output collection fails for another reason | The same: the child is killed and the failure is thrown. |
| Input is still being written when the child is killed | The output failure is thrown, not the input write's failure. |

**Why the child is killed:** the completion waits for exit before it drains output. If collection stops and the child lives, the child blocks on a full terminal, and the call never returns and reports nothing. `ExitTimeout` would bound that wait, but its default waits without end, and a timeout would not say why.

## `PtyResult`

| Member | Type | Description |
|---|---|---|
| `Output` | `ReadOnlyMemory<byte>` | Merged raw PTY output. |
| `ExitCode` | `int` | Child exit code. `128 + signal` for a Unix child that a signal ended. Equals `ExitStatus.ExitCode`. |
| `ExitStatus` | `PtyExitStatus` | Exit code plus the Unix termination signal ([Exit Status](core_session.md#exit-status)). |
| `GetText()` | `ReadOnlyMemory<char>` | Decoded text. No allocation when `DecodeOutput` was true. |
| `GetTextString()` | `string` | Decoded text as a string. |
| `Contains(string)` | `bool` | Searches the decoded text. |
| `Contains(ReadOnlySpan<byte>)` | `bool` | Searches the raw bytes without decoding. |
| `ContainsUtf8(string)` | `bool` | Searches the raw bytes for a UTF-8 pattern. |

Use `GetText()`, `Contains`, or `Output.Span` to inspect output. Use the [Display text](display_text.md) helpers to write PTY output to a host log or console.
