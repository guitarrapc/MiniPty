# Capture Specification

Contract of the **MiniPty.Capture** package.

## Purpose

`MiniPty.Capture` observes a PTY run from outside the child. It reads output while the child runs, and each read becomes a timestamped chunk.

MiniPty defines no recording format. Consumers build timelines or artifacts from `Chunks`. The display helpers make output readable on a host. They are not a recording format.

## API Contract

```csharp
PtyCaptureResult result = await PtyCapture.RunAsync(startInfo, options);
// result.Output          - merged raw PTY bytes
// result.GetText()       - decoded text (ReadOnlyMemory<char>)
// result.ExitCode
// result.ExitStatus      - exit code plus the Unix termination signal
// result.Chunks          - PtyCaptureChunk(TimeSpan Time, ReadOnlyMemory<byte> Data)
// result.GetTextChunks() - PtyCaptureTextChunk(TimeSpan Time, ReadOnlyMemory<char> Text)
```

| Rule | Behavior |
|---|---|
| Options | `PtyCaptureOptions.Completion` wraps `PtyCompleteOptions`. `MaxOutputBytes` bounds a capture as it bounds `CompleteAsync` ([Output limit](completion.md#output-limit)). Each chunk adds its time and its slice to the result. |
| Clock | `PtyCaptureOptions.TimeProvider` supplies the clock. The default is `TimeProvider.System`, which uses the read's own timestamp. Another provider is asked when the read is delivered, which is the same moment for output read after capture attached. |
| Chunk time | Elapsed time from session start (right after `Pty.Start`) to the end of the read that produced the chunk. Chunk times never decrease. |
| Early output | Output read before capture attached is timestamped when it is delivered. A read that ended before the origin counts as zero. |
| Session | `RunAsync` disposes the session before it returns. Disposal ends the child if it still runs ([Core session](core_session.md)). |
| Stable results | `Output`, the decoded text, `ExitCode`, and `ExitStatus`. `ExitStatus` is where a caller learns that a signal ended the child. |
| Not guaranteed | Chunk count and split points. They follow output reads. Reads that follow each other closely join one chunk, which takes the time of its first read (currently within 500 µs, up to 4 KiB and 2 ms). |

PTY output is a raw byte stream. Capture does not normalize newlines or strip control sequences. A sequence can span two chunks.

## Relationship To Core

Timestamped chunks are not part of `MiniPty` core. Core callers use streams and completion results. Capture callers opt in by referencing `MiniPty.Capture`.

Capture is a one-shot completion consumer, not a second consumer over `ReadOutputAsync`. It attaches a sink that the session writes into right after each read, on the thread that completed the read. Capture owns timestamping and decoding. The shared completion code owns lifecycle, stdin, the exit wait, and the post-exit drain.

## Lessons Learned

- **Read output while you wait for exit.** A child with large output fills the PTY buffer and blocks. A run that waits for end of output before it waits for exit deadlocks.
- **`OutputDrainGrace` starts at exit.** Closing the transport while the child still ran truncated output. Observe exit first, then let the bounded drain close a stalled transport.
- **Capture must not change the core contract.** It must not weaken `ReadOutputAsync` backpressure or make chunk boundaries public. A sink written where output is read needs no consumer thread and no per-read hand-off. Pooled segments without per-thread caches keep its cost the same on any thread.
- **Timestamp at the read, not at the consumer.** A chunk time is then the moment output became available, whatever the consumer's speed. A starved thread pool delays delivery, not the time.
- **Join close reads in the sink.** Drivers publish each read as it completes, so a sink that records each write records one chunk per ConPTY slice. The sink joins reads by their timestamps as they arrive, so it holds nothing back and needs no timer.
