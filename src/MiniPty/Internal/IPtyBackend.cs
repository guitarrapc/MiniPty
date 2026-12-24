namespace MiniPty.Internal;

/// <summary>
/// Thin internal runtime contract for an active PTY child. Platform backends implement this after
/// <c>WindowsPtyBackend.Start</c> or <c>UnixPtyBackend.Start</c>; <see cref="PtySession"/> is the sole
/// public coordinator. Not a launch plugin point—keep members mapped to session operations only.
/// </summary>
/// <remarks>
/// <see cref="IDisposable.Dispose"/> is called at most once, by the session, which admits only the first of
/// concurrent disposals. Other members can still run on other threads during and after it: caller threads, the
/// exit watcher, timers, and the output driver. So a backend must never use a native handle after Dispose has
/// released it; Windows hands a released handle's value to the next object the process opens.
/// </remarks>
internal interface IPtyBackend : IDisposable
{
    /// <summary>Gets the stdin stream: a <see cref="PtyInputStream"/> over the input queue.</summary>
    public Stream Input { get; }

    // Input. A write takes what the transport accepts now on the calling thread, and the rest is queued in order.
    // On Unix the exit watcher's loop, which also reads the session's output, writes the queue when the master can take
    // more. On Windows I/O completions on the overlapped input pipe write it as ConPTY reads input again.
    // PtyInputWrites turns a queued write into the caller's task or a blocking wait.

    /// <summary>
    /// Writes what the transport takes now and queues the rest in issue order. Returns the queued write, or null when
    /// everything was written. The caller keeps the memory unchanged until the write completes. When
    /// <paramref name="ownedBuffer"/> is set, the backend owns that pooled array, which backs
    /// <paramref name="bytes"/>, and returns it when done, also when this throws.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The session was disposed.</exception>
    /// <exception cref="IOException">Input is closed, or the transport failed.</exception>
    public PtyPendingInput? QueueInput(ReadOnlyMemory<byte> bytes, byte[]? ownedBuffer);
    /// <summary>As the memory overload. Bytes that must wait are copied into a pooled buffer.</summary>
    public PtyPendingInput? QueueInput(ReadOnlySpan<byte> bytes);
    /// <summary>Gives the backend the pump whose output driver writes queued input.</summary>
    public void SetOutputPump(PtyOutputPump pump);

    public int ProcessId { get; }
    public bool HasExited { get; }
    public int ExitCode { get; }
    /// <summary>
    /// Raw OS signal that terminated the child, observed after exit. Null on normal exit, before
    /// exit, when the wait status was lost (ECHILD), and always on Windows.
    /// </summary>
    public int? ExitSignal { get; }
    public PtySize Size { get; }
    public string? ActiveProcessName { get; }
    /// <summary>The terminal's echo and canonical-mode flags; null on Windows, after exit, and after disposal.</summary>
    public PtyInputMode? InputMode { get; }
    public void Resize(int columns, int rows, int pixelWidth, int pixelHeight);
    /// <summary>
    /// Clears the pseudo-console's screen buffer, for a frontend that has cleared its own display. A no-op where the
    /// platform has no such operation: Unix, and Windows on the in-box ConPTY. Like <see cref="Resize"/>, a no-op once
    /// the transport is closed.
    /// </summary>
    public void Clear();
    public void SendEof();
    public void Kill();
    public void Kill(PtySignal signal);
    /// <summary>
    /// Completes with the exit status once the OS reports that the child exited, or faults with
    /// <see cref="ObjectDisposedException"/> when the backend is disposed first. Continuations run
    /// asynchronously. Completion is driven by an OS exit notification, so waiting on it holds no thread.
    /// The task is created on first access, so a session whose exit nobody awaits never allocates it.
    /// </summary>
    public Task<PtyExitStatus> Exited { get; }
    /// <summary>
    /// Waits for the exit code without allocating when the exit is already known or no other internal wait
    /// is pending. For library-internal waits that await the result exactly once.
    /// </summary>
    public ValueTask<int> WaitForExitCodeAsync();
    /// <summary>
    /// Sets the listener notified, allocation-free, on the thread that observes child exit.
    /// </summary>
    public void SetExitListener(IPtyExitListener listener);

    // Output transport. Only the session's PtyOutputPump reads it, through the output driver this backend starts.

    /// <summary>
    /// Starts reading output for <paramref name="pump"/> with this backend's <see cref="IPtyOutputDriver"/>. Called
    /// once, by the session constructor. Windows starts a <see cref="WindowsOutputDriver"/>, and Unix registers the master
    /// on the exit watcher's loop; neither holds a thread per session. Throws when output cannot be started, such as a
    /// Unix master the loop cannot register; the session constructor then disposes the backend and the start fails.
    /// </summary>
    public void StartOutput(PtyOutputPump pump);
    /// <summary>
    /// Most bytes one output chunk hands a consumer. Platform backends return <see cref="PtyOutputPump.Capacity"/>, so
    /// a consumer that fell behind takes all contiguous output at once; a scripted backend returns
    /// <see cref="PtyOutputPump.PublishSize"/>, so that tests can hand its full-size reads out one at a time.
    /// </summary>
    public int OutputChunkLimit { get; }
    /// <summary>
    /// Whether <see cref="PtySession.ReadOutputAsync"/> joins the reads of a burst into larger chunks, as the bridges'
    /// reads do (<see cref="PtyOutputCoalescing"/>). True for ConPTY: it hands a flood over in writes of about 256 B, and
    /// output is never read on the consumer's thread there, so a consumer that keeps up would otherwise be woken on a
    /// thread-pool thread once per write. False on Unix, where such a consumer reads a flood on its own thread instead,
    /// and joining would hand the reads back to the I/O loop. Scripted backends keep the default, so their tests see each
    /// read.
    /// </summary>
    public bool JoinsOutputBursts => false;
    /// <summary>
    /// Output silence, in milliseconds, that the post-exit drain takes to mean the transport has nothing more:
    /// counted after child exit before the transport is closed, and again after the close before output is ended
    /// without it. Platform backends return <see cref="PtyOutputPump.DefaultPostExitQuietMs"/>; a scripted backend
    /// whose reads are paced by sleeps lengthens it, so that a test's timing margin does not depend on how promptly
    /// a loaded host schedules its threads.
    /// </summary>
    public int PostExitQuietMs { get; }
    /// <summary>
    /// Whether closing the transport makes it send the output it still holds, so that the post-exit drain may close it
    /// on quiet before anything was read. Without it, a one-shot completion waits for its first read, or for its grace,
    /// because ConPTY can send its first frame after a fast child has exited. True only for an in-box ConPTY without
    /// <c>ReleasePseudoConsole</c>: build 20348's host writes its frame as it closes, and for a child that writes
    /// nothing it writes nothing before the close, so the wait cost that child the whole grace.
    /// </summary>
    public bool CloseSendsHeldOutput { get; }
    /// <summary>
    /// Whether the backend tells the pump when the transport's host has exited
    /// (<see cref="PtyOutputPump.OnTransportHostExited"/>). A host that still runs can still write, however long reads have
    /// been quiet, so the post-exit drain then ends output itself only after that exit, or once the host is at rest
    /// (<see cref="HostRestStamp"/>). It must have its final value when
    /// <see cref="CloseOutputTransport"/> returns. True for ConPTY, except where the console host could not be watched.
    /// </summary>
    public bool ReportsHostExit { get; }
    /// <summary>
    /// How long, in milliseconds, reads may stay quiet after the close while the host still runs
    /// (<see cref="ReportsHostExit"/>) before output fails with <see cref="TimeoutException"/>. A scripted backend shortens it.
    /// </summary>
    public int HostExitTimeoutMs => PtyOutputPump.DefaultHostExitTimeoutMs;
    /// <summary>
    /// While the host runs (<see cref="ReportsHostExit"/>): a value that changes whenever the host has run, or -1 while it
    /// has work to do or is kept from doing it. Two equal samples mean that it did nothing in between because it had
    /// nothing to do. A scripted backend's host is never at rest unless it says so.
    /// </summary>
    public long HostRestStamp => -1;
    /// <summary>Gets whether the transport was closed, after which reads report end of output without blocking.</summary>
    public bool IsOutputClosed { get; }
    /// <summary>
    /// Closes the transport so the output driver reaches end of output: the pseudo-console on Windows (output already
    /// produced still drains), the master on Unix (released once the loop's registration and any in-flight call let go).
    /// Afterwards <see cref="Resize"/> is a no-op. It must not wait: the post-exit drain calls it on a timer that every
    /// session shares.
    /// </summary>
    public void CloseOutputTransport();
}
