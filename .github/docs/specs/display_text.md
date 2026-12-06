# Display Text Specification

Contract of `PtyOutput.ToDisplayText` and the related display helpers.

## Purpose

PTY sessions and capture return a raw terminal byte stream. Written as-is to the parent console, that stream can clear the screen, move the cursor, or change terminal modes.

For logs and other readable host output, convert decoded PTY text with `PtyOutput.ToDisplayText`.

```csharp
string plain = PtyOutput.ToDisplayText(result.GetText(), PtyOutputDisplayMode.PlainText);
```

## Modes

| Mode | Purpose |
|---|---|
| `Raw` | Returns the input unchanged, for recording, replay, or custom handling. |
| `PlainText` | Removes CSI, OSC, and bell. Converts `\r\n` and a lone `\r` to `\n`. |
| `AnsiText` | As `PlainText`, but keeps SGR sequences (`CSI ... m`) for colored host output. |

## Capture Helpers

`MiniPty.Capture` adds `PtyCaptureResult.ToDisplayText(mode)`, `ToDisplayTextFromOutput(mode)`, and overloads for a `PtyCaptureTextChunk` list. They merge the chunk text and then call `PtyOutput`.

## Non-goals

Display text conversion is best-effort. It is not VT emulation, TUI replay, protection against terminal injection, or a faithful copy of `\r` overwrites. Unknown or malformed sequences can stay in the output. Callers that need progress lines exactly as the child drew them use `Raw`.
