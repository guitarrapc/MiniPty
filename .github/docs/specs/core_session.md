# Core Session Specification

The user-facing contract of the **MiniPty** core session API: what `Pty.Start` starts, and what a `PtySession` guarantees. Session flow, cancellation, EOF, drain, disposal details, and failure behavior are in [Lifecycle](lifecycle.md). One-shot completion is in [Completion](completion.md).

Terms: **the host** is the process that calls MiniPty. **The child** is the process that `Pty.Start` starts. **The console host** is the `conhost.exe` or `OpenConsole.exe` process behind a Windows pseudo-console. **The frontend** is the terminal emulator or display that renders the output.

## Entry Point

`Pty.Start(PtyStartInfo)` starts the child on a new pseudo-terminal and returns a `PtySession`. It does not wait for the child to exit.

| `PtyStartInfo` member | Default | Behavior |
|---|---|---|
| `FileName` | Required | Executable path or name ([Program Lookup](#program-lookup-windows)). On Windows, a `.bat` or `.cmd` file runs through `cmd.exe` ([Batch Files](#batch-files-windows)). |
| `Arguments` | Empty | A program gets each item as one argument, quoted by the MSVCRT rules. A batch file gets each item as one parameter, escaped for `cmd.exe`. |
| `CommandLine` | Null | A pre-escaped Windows command line, passed without escaping, also to a batch file. Exclusive with `Arguments`. Unsupported on Unix. |
| `WorkingDirectory` | Null | Null inherits the host's working directory. |
| `Size` | 80x24 | Clamped at spawn and on `Resize`: 1–32767 on Windows (ConPTY's signed 16-bit `COORD`), 1–65535 on Unix (`winsize`). `PtySession.Size` reports the applied value. |
| `Environment` | Null | An overlay on the starting environment ([Spawn Environment](#spawn-environment)). |
| `InheritEnvironment` | `true` | `false` starts from a minimum ([Starting from the minimum](#starting-from-the-minimum)). |
| `TerminalName` | Null | The Unix `TERM`. Ignored on Windows. |
| `InheritCursor` | `false` | Windows: start at the frontend's cursor, not on a cleared screen ([Inherited Cursor](#inherited-cursor)). Ignored on Unix. |
| `KillProcessTree` | `false` | End every process the child started ([Process Tree](#process-tree)). |
| `ConPty` | Null | A loaded `ConPtyLibrary` runs the session on that out-of-band ConPTY instead of the in-box one. Windows only ([Out-of-band ConPTY](#out-of-band-conpty)). |

- **Start failure.** A program that cannot start, or a `WorkingDirectory` that cannot be entered, fails `Pty.Start` with `Win32Exception` on every platform. On Unix, `NativeErrorCode` is the child's `errno` ([Start failure report](../references/pty_crossplatform.md#start-failure-report)). Other cases are in [Failure Behavior](lifecycle.md#failure-behavior).
- **No NUL.** A NUL in `FileName`, an argument, or `WorkingDirectory` throws `ArgumentException` before anything is created, on every platform. A NUL in `CommandLine` does so on Windows. On Unix, any `CommandLine` throws `PlatformNotSupportedException` first.
- **Why no NUL.** The OS reads each value as a NUL-terminated string. With a NUL, the program that starts is not the one the string names, so a caller that checked the string checked something else.

## Batch Files (Windows)

`CreateProcess` runs a batch file through `cmd.exe`, which does not parse its command line by the MSVCRT rules. So an argument quoted for a program can close the quoting of `cmd.exe` and run a command. `x" & echo INJECTED & "` printed `INJECTED` from a script that only echoed `%1`, so a host that passes user input to a `.cmd` shim would run that user's commands.

When `FileName` names a batch file and `CommandLine` is null or empty, MiniPty starts `cmd.exe` itself:

| Rule | Behavior |
|---|---|
| Interpreter | `cmd.exe` from the system directory, never from `ComSpec`, as `cmd.exe /e:ON /v:OFF /d /c ""script" args"`. `/d` skips AutoRun commands, `/v:OFF` stops `!name!` expansion, and `/e:ON` enables the percent escape. The registry can change all three defaults, so all three are explicit. |
| Quoting | An argument is quoted when it is empty, ends with `\`, or contains a character other than an ASCII letter, an ASCII digit, or one of `#$*+-./:?@\_`. A quote inside is doubled. Backslashes before a quote, or before the closing quote, are doubled. |
| Percent | Each `%`, in an argument or the script path, becomes `%%cd:~,%`. That is an empty substring of the current directory, so no `%name%` expands. |
| Detection | By the extension of the name that Windows opens, after `.` and `..` are resolved and trailing spaces and dots are removed. `script.cmd.` and `script.cmd\sub\..` are batch files. A name that no file matches, such as `script.cmd\`, also counts, so it fails in the search. A file that starts with `MZ` is a program and never reaches `cmd.exe`. |
| Search | MiniPty searches in the order of `CreateProcess` ([Program Lookup](#program-lookup-windows)), never in `WorkingDirectory`. `cmd.exe` gets the full path, so its own search does not run. Failures are those of `CreateProcess`, such as `ERROR_FILE_NOT_FOUND`, `ERROR_ACCESS_DENIED` for a directory, and `ERROR_BAD_EXE_FORMAT` for an empty file. |
| Delivered | Each argument is one script parameter, as MiniPty wrote it. `%~1` removes only the outer quotes, so `C:\dir\` arrives as `C:\dir\\`. A program behind a `%*` shim gets each argument unchanged when it parses with the UCRT, as the .NET apphost does. |
| Rejected | `ArgumentException` before the start for a CR, LF, or NUL in an argument, and for these or a quote in the file name. The resolved full path is checked for the same characters and a trailing backslash. `cmd.exe` drops CR and ends its line at LF or NUL, so no quoting can deliver them. |
| Length | A command line over 8191 characters, the `cmd.exe` limit, is rejected the same way. It is counted as written: program name, switches, full script path, quotes, and escapes (a `%` takes 8). Without the check, `cmd.exe` would fail after the start with "The command line is too long". |

Not covered:

- A raw `CommandLine` passes unchanged, and `cmd.exe` then runs with the registry's defaults, AutoRun included.
- A script that passes an argument to `cmd /c`, or uses `%~1` without quotes in a command, can still run it. Only the script can prevent that. The same applies to `cmd.exe /c` started with user input in `Arguments`.
- A file replaced by a script after the `MZ` check reaches `cmd.exe` with program quoting. That needs write access to the file or its directory, which already decides what the child runs.

Design decisions:

- **Escape, do not reject.** Shims receive paths, URLs, version ranges, and JSON, which contain `&`, `%`, `^`, and quotes. MiniPty rejects only what no quoting can deliver.
- **Doubled quotes are a trade-off.** `cmd.exe` toggles its quoting on every `"` and ignores a backslash before it, so only `""` keeps the quoting. The pre-2008 parsers (`CommandLineToArgvW`, `msvcrt.dll`) read `""` as a quote that ends the quoting, so through a `%*` shim `x" --evil "` arrives as three arguments.
- **Quotes stay allowed.** For such a program that is an argument injection, not a command injection. MiniPty cannot tell which parser a program uses, and a rejected quote would break JSON for UCRT programs. So the README tells a host that forwards user input to such a program to reject the quote itself.

## Program Lookup (Windows)

On Unix, the child searches its final `PATH` before `execve` ([pty_crossplatform.md](../references/pty_crossplatform.md)). On Windows, `CreateProcess` searches the host's directories and the host's `PATH`, and ignores the child's environment block. So a tool on the child's `PATH` started by name on Unix but failed with `ERROR_FILE_NOT_FOUND` on Windows. MiniPty removes that difference.

| Rule | Behavior |
|---|---|
| Which names | Windows: no root, and no leading `.\`, `..\`, `./`, or `../`. Unix: no `/`. |
| When | `Environment` sets or removes `PATH` (any case), or `InheritEnvironment` is `false`. MiniPty then searches, also when the child's `PATH` equals the host's. Otherwise `CreateProcess` searches, at no added cost. |
| Where | The order of `CreateProcess`, with the child's `PATH`: the host executable's directory, the host's current directory, the system directory, the 16-bit system directory, the Windows directory, then each fully qualified `PATH` entry as written. The current directory is skipped when `NoDefaultCurrentDirectoryInExePath` is set and the name has no backslash. It is never `WorkingDirectory`. A name with a directory part is searched the same way. |
| Relative entries | Skipped: empty, `.`, relative, drive-relative (`C:dir`), and root-relative (`\dir`) entries. The child still gets its `PATH` unchanged. |
| `.exe` | Appended when the last component has no `.`, as `CreateProcess` does. `tool` finds only `tool.exe`. `.com` and `PATHEXT` are not used, so a shim needs its extension: `npm.cmd`, not `npm`. |
| Started | The file found becomes the application name. The command line keeps the name as given, so `argv[0]` does not change. |
| Failure | `Win32Exception` before anything is created: `ERROR_FILE_NOT_FOUND`, or `ERROR_ACCESS_DENIED` when a directory of the name comes first. |
| Batch files | The same condition and order apply ([Batch Files](#batch-files-windows)). Otherwise MiniPty searches the host's `PATH` as `CreateProcess` does: an empty entry before the last semicolon is the current directory, a relative entry is relative to it, and a quoted or padded entry matches nothing. A batch file with a raw `CommandLine` stays with `CreateProcess`. |
| Long paths | A rooted or dot-relative path of 260 characters (`MAX_PATH`) or more also becomes the application name, because `CreateProcess` cannot parse it (`ERROR_FILENAME_EXCED_RANGE`). It starts only with `LongPathsEnabled` and a `longPathAware` manifest, which `dotnet.exe` has and a default .NET apphost does not. Elsewhere it fails with `ERROR_FILE_NOT_FOUND`. A long `WorkingDirectory`, a bare name on a long `PATH` entry, and a batch file under a long path are not covered. |

Design decisions:

- **"Sets or removes", not "differs from the host's".** The behavior depends on `Environment` and `InheritEnvironment` only, not on the host's environment at spawn. Rejected: a MiniPty search for every name, which costs an allocation and probes for a result that `CreateProcess` gets anyway.
- **Skip relative entries.** `CreateProcess` reads them against the host's current directory, even with `NoDefaultCurrentDirectoryInExePath` set. The caller cannot see that directory, and `extra + ";" + path` with an empty `extra` writes such an entry by accident.
- **No `PATHEXT`.** A `.bat` or `.cmd` extension is the one signal that `cmd.exe` parses a script, which needs batch escaping. With `PATHEXT`, a bare name could become a script that the caller never wrote.
- **A raw-`CommandLine` batch file stays with `CreateProcess`.** A script given as the application name gets its command line rebuilt with broken quoting: `"x y"` ran `x`.
- **Trust.** The overlay's `PATH` chooses the program, as on Unix. A host that builds `Environment` from an untrusted source gives that source the choice: a writable fully qualified entry can supply any program that the fixed locations do not hold, and a UNC entry makes the host authenticate to that server. The fixed locations come first, so a child `PATH` cannot replace `cmd.exe`. To pin the program, pass a full path.

## Untrusted Program Names and Paths

MiniPty starts the program that a name resolves to. It is not a sandbox. A host that builds `FileName`, an argument, or `WorkingDirectory` from untrusted input must check what the OS resolves, not the string:

| Case | What runs or opens |
|---|---|
| `..`, trailing dots and spaces, `/` | Windows resolves them as `Path.GetFullPath` does, also for a long path. `C:\allowed\..\..\Windows\System32\cmd.exe` is `cmd.exe`. |
| A leading `.\` or `..\` | Relative to the host's current directory, which any thread can change, not to `WorkingDirectory`. On Unix, `./tool` is relative to `WorkingDirectory` when one is set. |
| A leading `\\?\` | Not normalized, by Windows or by `Path.GetFullPath`. With backslashes, it starts the program it names. |
| A UNC name | The host connects and authenticates to the server before the child starts. |
| A NUL | Rejected ([Entry Point](#entry-point)). |
| A batch file | Arguments are escaped ([Batch Files](#batch-files-windows)), but the script can still run what an argument holds. `x.cmd::$DATA` is not a batch file and fails with `ERROR_BAD_EXE_FORMAT`. |

To check a program, resolve it with `Path.GetFullPath`. Compare the result with the allowed programs, or with an allowed directory plus its separator, so that `C:\allowed-but-not` does not pass for `C:\allowed`. Pass that full path as `FileName`, so that a later change of the current directory has no effect.

## Spawn Environment

`Environment` is an overlay, not a replacement block. It applies on top of the host's environment, or of the minimum when `InheritEnvironment` is `false`. Why: a Windows child can fail to start without a variable such as `SystemRoot`, and a replacement block makes that omission easy.

| Value | Behavior |
|---|---|
| `null` overlay | The starting environment does not change. |
| `["KEY"] = "value"` | Sets or overrides `KEY`. |
| `["KEY"] = null` | Removes `KEY`. A missing key is not an error. |
| `["KEY"] = ""` | Sets an empty value. Windows children see it as missing. |

- Keys are case-insensitive on Windows and case-sensitive on Unix. For equal keys, the last in enumeration order wins.
- `Pty.Start` rejects an empty name, a name with `=`, and a name or value with a NUL.
- On Unix, MiniPty removes inherited `TMUX`, `TMUX_PANE`, `STY`, `WINDOW`, `WINDOWID`, `TERMCAP`, `COLUMNS`, and `LINES` before the overlay, so a fresh PTY does not inherit the parent terminal's state. The overlay can still set them.
- On Unix, `TerminalName` sets `TERM` after the overlay. Without `TerminalName` and without a remaining `TERM`, MiniPty sets `TERM=xterm-256color`, unless the overlay removed `TERM`. An explicit empty `TERM` stays empty.
- On Windows, `TerminalName` does not set `TERM`. Pass `Environment["TERM"]` instead.

### Starting from the minimum

A web host's environment holds connection strings, cloud credentials, and tokens that its shells must not receive. With inheritance, the host must remove each key, so it must know every key, also keys added later. `InheritEnvironment = false` reverses that: a host variable reaches the child only when `Environment` names it, for example `["PATH"] = Environment.GetEnvironmentVariable("PATH")`.

| Platform | Minimum | Why |
|---|---|---|
| Windows | `SystemRoot`, set to the Windows directory | Without it, Windows PowerShell did not start (`8009001d`, a cryptographic provider that did not load). |
| Unix | Nothing. `TERM` follows `TerminalName`. | MiniPty searches `/bin:/usr/bin` for `FileName` when the child has no `PATH`. Shells set a default `PATH` of their own. |

On Windows, MiniPty searches for `FileName` itself ([Program Lookup](#program-lookup-windows)), so it finds `cmd.exe` without a `PATH`. A batch file with a raw `CommandLine` is the exception. A shell gets less than a login gives it, so the host passes what its shells need:

| Missing | Effect |
|---|---|
| `PATH` (Windows) | `cmd.exe` finds an external command only in its current directory, the host's unless `WorkingDirectory` is set. |
| `TEMP`, `TMP` | A Windows program gets the Windows directory as its temporary directory, which a standard user cannot write. |
| `HOME`, `USERPROFILE`, `APPDATA` | Programs have no location for settings. |
| `LANG` (Unix) | Programs use the C locale. |

- **A `bool`, not an enumeration of starting points.** An allow-list is an overlay that the caller builds. A new minimum on a future Windows changes the list, not the API. A start from a user account (`HOME`, `USER`, `SHELL`) would need a third value, but MiniPty does not switch users, and a login shell (`bash -l`) builds it.
- **Not a sandbox.** The option keeps the host's variables out of the child's environment, and nothing more. A child that runs as the same user can still read them from the OS, for example from `/proc/<host pid>/environ`. To expose PTYs to untrusted users, isolate the child outside MiniPty (OS users, containers, sandboxing).

## Process Tree

By default, ending a session ends the child and only the descendants that the terminal ends with it ([Descendants](lifecycle.md#descendants)). `KillProcessTree = true` ends the whole tree:

- **Windows.** The child joins a kill-on-close job object at creation, through `PROC_THREAD_ATTRIBUTE_JOB_LIST`, and its descendants inherit the job. So a fast child cannot exit or start a descendant outside the job, as it could if it started suspended and was assigned later. A host crash ends the tree only while the session's handle is the job's only handle, so that handle is never inherited or duplicated. The console host is not in the job, and ends when the pseudo-console closes.
- **Unix.** Signals go to the child's process group. The child leads its own session and group (`setsid`), so the group id is the child's pid. A group id names the group only while the child or its zombie holds the pid. So MiniPty reports the exit at once (`waitid` with `WNOWAIT`), but keeps the zombie until the group has had `SIGKILL`.

| Rule | Windows | Unix |
|---|---|---|
| Ends the tree | `Dispose`, `Kill`, and any end of the host, a crash included. `Kill` works also after the child exited, so `Kill` and `Dispose` end the same processes. | `Dispose`: `SIGHUP` to the group, then `SIGKILL` after the 1 s grace, or at once when the child has exited. `Kill()` and `Kill(PtySignal)` signal the group, also after the child exited. A normal host exit sends `SIGKILL` to the group. |
| Does not end it | The child's own exit. The session owns the tree until disposal. | The child's own exit. A crash or `SIGKILL` of the host, which runs no code. |
| Escape | Not possible. A program that asks for `CREATE_BREAKAWAY_FROM_JOB` fails to start. | A descendant in its own process group, such as a job-control job or a daemon that calls `setsid`. |
| Host in a job | Supported. Jobs nest, as under CI runners and editors. | Not applicable. |
| Failure | A job that cannot be created fails `Pty.Start`. There is no fallback. | Nothing fails at start. A child that code outside MiniPty reaped no longer holds the group id, and the group gets no signal. |

The option is off by default because it also ends programs that the user started on purpose, such as an editor window.

## Ctrl+C

A written Ctrl+C (`0x03`) interrupts the child as the keystroke does in a terminal. On Unix, the line discipline sends `SIGINT` to the foreground process group. On Windows, ConPTY raises `CTRL_C_EVENT` for the attached processes. A program that reads raw input gets the byte instead.

- Output already in flight still arrives: a few KiB on Windows during a flood, and up to hundreds of KiB on Linux, where the delay varies ([platform lessons](platform_support.md#lessons-learned)).
- On Unix, the child's signal dispositions are reset before it runs, so it does not inherit a `SIGINT` that the host ignores.
- On Windows, `Kill(PtySignal.Interrupt)` terminates the child, as every `Kill` does there. To interrupt, write Ctrl+C.

**A Windows host that ignores Ctrl+C.** A process ignores Ctrl+C after `SetConsoleCtrlHandler(NULL, TRUE)` or when created with `CREATE_NEW_PROCESS_GROUP`. Git Bash (MSYS2) starts native programs that way. Windows copies this into every child, whatever its creation flags. So while the host ignores Ctrl+C, the start clears that with `SetConsoleCtrlHandler(NULL, FALSE)` and sets it again once the child exists. The attribute affects only the console that a process is attached to, and the pseudo-console is never the host's, so the host loses nothing.

**Cost.** Each start in such a host has a window of a few milliseconds, shared by concurrent starts. In it, a Ctrl+C typed into the host's own console reaches the host's handlers, and processes started elsewhere inherit the cleared attribute. A host that changes the attribute during a start can find it set again. A host that processes Ctrl+C pays one memory read per start.

**Rejected: clear the child's attribute instead.** That writes an undocumented field into a suspended child's process parameters, which security products flag as command-line spoofing. The host's attribute changes only through the documented call.

## Inherited Cursor

ConPTY keeps its own screen buffer and assumes that the frontend's screen starts empty. So the first output of the in-box ConPTY clears the screen (`ESC[2J ESC[H`) and erases what the frontend showed before: an editor banner such as VS Code's `initialText`, or the prompt of the terminal that a console app runs in. The out-of-band console host measured does not clear ([reference](../references/pty_crossplatform.md#out-of-band-conpty)). A Unix PTY has no screen model, so the child continues at the frontend's cursor.

`InheritCursor = true` gives Windows the Unix behavior. ConPTY first asks the frontend for the cursor position (`ESC[6n`) and continues there without a clear. The option is off by default because the frontend must answer:

| Rule | Behavior |
|---|---|
| Answer | The frontend writes a cursor position report (`ESC[row;columnR`) to the session input. Terminal emulators do this on their own. With [Console](console.md), the host terminal answers if `Attach` runs before the output pump writes the query. |
| Until answered | The whole child stalls, whether or not it writes. The in-box ConPTY has no timeout. The out-of-band console host waits 1 s. A late answer resumes the child. |
| Input meanwhile | Held in order, and delivered after the answer. So a Ctrl+C typed at what looks like a hang ends the child when the answer arrives. |
| The report | ConPTY consumes it. A second report did not reach a child that reads line input. |
| Output-only consumers | `CompleteAsync`, Capture, and other consumers that never write input must leave the option off, or write a report themselves. |
| Never answered | `Kill` and `Dispose` still end the session. As it ends, the in-box console host emits the startup output it skipped, clear screen included. |

On Windows Server 2022, and possibly other builds before Windows 11 24H2, a waiting in-box console host never exits and spins on a CPU core once its input closes. So on a build without `ReleasePseudoConsole`, MiniPty writes it a report (`ESC[1;1R`) as the transport closes. It does so also when the frontend answered, once the child has exited or is being ended. A stray report at the end, which an older console host reads as F3, costs less than a spinning process. The console host then writes once more, so disposal keeps the output pipe open for it ([Drain, kill, and disposal](lifecycle.md#drain-kill-and-disposal)). A process should await `DisposeAsync` before it exits.

**Rejected: answer the query for the frontend after a timeout.** MiniPty does not know the frontend's cursor position, and a made-up one puts ConPTY's screen model out of step with the display. A frontend that cannot answer leaves the option off. [InheritCursorWait.cs](../../../samples/SingleFiles/InheritCursorWait.cs) shows each case as a timeline.

## Out-of-band ConPTY

The in-box ConPTY is `kernel32.dll` plus the `conhost.exe` of the user's Windows build. On the builds measured (Windows 11 26100 and 26200), that console host:

- drops Sixel and Kitty graphics, and the OSC 11 and XTGETTCAP queries,
- answers device attributes, cursor position, and DECRQSS itself, instead of the frontend,
- reorders forwarded sequences relative to text, and has no clear operation,
- forwards mouse modes and DECCKM only when the child enabled VT input (`ENABLE_VIRTUAL_TERMINAL_INPUT`).

So a terminal emulator on it cannot show images or answer color queries, and its behavior changes with Windows updates. MiniPty cannot change that: other `CreatePseudoConsole` flags left the output unchanged, and `kernel32.dll` exports no clear ([reference](../references/pty_crossplatform.md#out-of-band-conpty)).

Microsoft publishes the ConPTY that Windows Terminal uses as the NuGet package `Microsoft.Windows.Console.ConPTY`: `conpty.dll` plus `OpenConsole.exe`. MiniPty ships neither file and does not depend on the package. An application that wants it brings its own.

| Rule | Behavior |
|---|---|
| Opt-in | Load the DLL with `ConPtyLibrary.Load(absolutePath)` or `TryLoadFromApplicationDirectory()`, and set `PtyStartInfo.ConPty`. Per session, never detected, never process-wide: a transitive package must not change every session, and a process-wide switch would hide which implementation a session used. |
| Loading | Absolute path only, because a bare name could bind a `conpty.dll` that an OS ships. One instance per path, for the process lifetime. The contract is the exports, not the version: `Load` throws `EntryPointNotFoundException` when one of the five `Conpty*` functions is missing. `FileVersion` is for diagnostics. |
| Console host | `conpty.dll` starts `OpenConsole.exe` from its own directory or an architecture subdirectory, else the in-box `conhost.exe`, without an error. `HasConsoleHost` reports which before the first spawn. |
| Staging | MiniPty's `buildTransitive` targets copy the console host into the output when the package is referenced (`MiniPtyStageConPtyHost=false` disables this). A 32-bit `conpty.dll` gets all three architectures in `x86\`, `x64\`, and `arm64\`, because a 32-bit process on 64-bit Windows needs the OS architecture's console host (a 32-bit one gave `STATUS_DLL_INIT_FAILED`, and `SysWOW64` has no `conhost.exe`). An x64 process on ARM64 gets the x64 console host, which works under emulation ([Verification](platform_support.md#verification)). |
| Flags | Only `InheritCursor`. Other bits changed meaning between package versions. |
| End of output | After the child attaches, MiniPty releases the console server (`ConptyReleasePseudoConsole`), so the console host exits with its last client and output ends on the pipe break. The in-box ConPTY does the same from Windows 11 24H2 (`ReleasePseudoConsole`). Older in-box builds end output when the drain closes the transport, after 100 ms of quiet. |
| Startup query | The console host asks for Primary Device Attributes (`ESC[c`) at start and consumes the first answer. MiniPty never answers for the frontend, because a second answer reaches the child as keystrokes. The verified version waits for it only with `InheritCursor`. Versions before 1.25 waited 3 s per session. |
| Child queries | Forwarded to the frontend, never answered by the console host, so the child waits for the frontend. A read-only consumer (`CompleteAsync`, Capture) of such a child is better served by the in-box ConPTY, which answers itself. |
| `Clear()` | `PtySession.Clear()` and `PtyTerminal.Clear()` clear the console host's buffer (`ConptyClearPseudoConsole`) without output. The next output goes to row 1. No-op in-box and on Unix. |
| Verified version | `1.25.260930003`, pinned for tests and Windows samples only. Any version loads. 1.25 is the recommended minimum, because of the startup query. |
| Unix | `Load` throws `PlatformNotSupportedException`. `TryLoadFromApplicationDirectory` returns null. |

Trust: `Load` runs native code with the process token, and the DLL starts the console host by full path from its own directory, never by a search. So the trust boundary is the directory of the files, as for the application's own binaries. A path on a network share or removable media is accepted, because the application loads its own code from there too. Both files are Authenticode-signed by Microsoft, `conpty.dll` imports only Windows API sets, and `ConptyCreatePseudoConsoleAsUser` is not exposed.

MiniPty ships no binary because it cannot place the console host in every consumer's layout, because the version and its security updates belong to the application, and because most consumers only read output and do not need a 1 MB console host.

## Session Contract

| Member | Behavior |
|---|---|
| `Input`, `Output` | Raw byte streams, no line-ending translation, stdout and stderr merged. `Output.ReadAsync` never blocks the calling thread. `Read` and `Write` block, per the `Stream` contract. |
| `ReadOutputAsync` | Persistent bytes-only output as `IAsyncEnumerable<PtyOutputChunk>` ([Backpressure](#backpressure)). |
| `WriteInputAsync` | UTF-8 text or raw bytes. Never blocks the thread ([Caller Context](#caller-context)). Writes arrive in issue order. The task reports cancellation, closed input, and failure ([Cancellation](lifecycle.md#cancellation)). Does not close stdin. |
| `SendEof()` | Ends stdin per platform, after every earlier write ([EOF](lifecycle.md#eof)). |
| `Resize` | Applies a new size, and on Unix optional pixel dimensions (clamped to `ushort.MaxValue`, 0 is unknown). Windows ignores pixels. See below. |
| `Clear()` | Clears the pseudo-console buffer on the out-of-band ConPTY. No-op in-box, on Unix, and after the transport closes. Throws only after disposal, or when the OS call fails while the child runs. |
| `WaitForExitAsync` | Returns `PtyExitStatus`. Cancellation stops the wait, not the child. Without a cancelable token, every call returns the same task. Disposal before the exit is observed fails it with `ObjectDisposedException`. A wait started earlier still reports an exit observed before disposal. After disposal, read `ExitStatus`. |
| `CompleteAsync` | One-shot input, wait, drain, and result ([Completion](completion.md)). |
| `Kill()` | Terminates the child, or the tree with `KillProcessTree`. Does not release handles. |
| `Kill(PtySignal)` | Unix: sends the signal through the pidfd on Linux, else with `kill(2)` after a check that the pid is still an unreaped child. Never after MiniPty reaped the child. Without a pidfd, a child of the host that reused the pid after other code reaped the child would get it. With `KillProcessTree`, the group gets it. Catchable signals can be handled or ignored. Windows: terminates the child (node-pty parity). An undefined value throws `ArgumentOutOfRangeException`. |
| `HasExited`, `ExitCode` | The exit that the exit watcher observed. Never blocks or reaps. `ExitCode` is null before exit. On Unix, a child disposed while running reports its own exit, 129 (`SIGHUP`), or 137 (`SIGKILL`). |
| `ExitStatus` | `PtyExitStatus` after exit, null before. |
| `ActiveProcessName` | Unix: the foreground process name, for title polling, from `tcgetpgrp`, with no `ps` helper. After a pipeline leader exits, a remaining group member. Null on Windows. |
| `InputMode` | Unix: `Echo` and `Canonical`, as the child last set them. See below. |
| `Dispose`, `DisposeAsync` | End a running child and release handles without blocking. See below and [Drain, kill, and disposal](lifecycle.md#drain-kill-and-disposal). |

**Resize.** Child exit never makes `Resize` fail, because GUI hosts send layout changes without regard to exit. While the transport is open, the size is applied, and a running child gets `SIGWINCH` on Unix, or `WINDOW_BUFFER_SIZE_EVENT` on Windows if it enabled window input. After the transport closes, or after the console host has ended (Windows 11 24H2 and later, and out-of-band, a few milliseconds after the child), it is a no-op that keeps `Size`. It throws only after disposal, for invalid pixels, and when the OS call fails while the child runs.

**InputMode.** Echo off with canonical mode on is how a program reads a password, so a host that types for a user (an agent, a test script) can check it first. Each read allocates nothing, so a host can poll it. It sees only this terminal, not one that tmux or ssh runs. Only these two flags are exposed: hosts act on them, and their bits differ between Linux and the BSDs. Setting them is out of scope ([Terminal N13](terminal.md#non-goals)). Null on Windows, after exit, and after disposal.

**Disposal.**

- Unix: `SIGHUP` first, so a shell saves its history. `SIGKILL` after 1 s, or at normal host exit if that comes first.
- Windows: the child is terminated, and closing the pseudo-console ends every attached process.
- In-flight reads and exit waits fail with `ObjectDisposedException`. `DisposeAsync` completes once output reading has stopped. Chunk memory is invalid after either call. Repeated and concurrent calls are safe.
- A Unix host ended within the grace by a crash, or by a signal it does not cancel (such as `SIGTERM` to a console app), never sends the kill, so a child that ignores `SIGHUP` survives. Two remedies:
  - Call `Kill()` before `Dispose`. This ends the child at once but skips the hang-up, so an interactive shell cannot pass the hang-up to a running background job.
  - Cancel the signal, end the sessions as the App exit row of [GUI Hosts](#gui-hosts) shows, and exit normally. The normal exit sends the remaining kills.

## Exit Status

`PtyExitStatus` reports `ExitCode` and `Signal`:

- `ExitCode` equals `PtySession.ExitCode`. On Unix, a signal-ended child reports `128 + signal` (143 for `SIGTERM`), not node-pty's 0, so a killed child never reads as success.
- `NodePtyExitCode` is node-pty's frontend shape: zero when `Signal` is present, otherwise `ExitCode`. Terminal bridges use it.
- `Signal` is the raw OS number (`WTERMSIG`). It is null on a normal exit, when the wait status was lost (`ECHILD`), and always on Windows.
- `PtySignal` values are logical, mapped per platform, because `SIGUSR1` and `SIGUSR2` differ between Linux and macOS/FreeBSD.
- `PtyResult.ExitStatus` (`CompleteAsync`) and `PtyCaptureResult.ExitStatus` (`PtyCapture.RunAsync`) carry the same status, because `ExitCode` alone cannot tell `SIGTERM` from an exit with 143.

## Embedder Patterns

MiniPty core is the PTY transport for several embedder shapes ([spec.md](../spec.md)). They differ only in who reads output and who writes input.

| Use case | Output consumer (exactly one) | Input source | Packages |
|---|---|---|---|
| **1. General transport** | Embedder (`ReadOutputAsync` or raw `Output`) | Embedder (`WriteInputAsync`) | **MiniPty** |
| **2. One-shot record** | `PtyCapture.RunAsync` | `PtyCompleteOptions` or capture options | **MiniPty.Capture** |
| **3. Interactive host** | Embedder `ReadOutputAsync` (record, write host `stdout`) | **MiniPty.Console** keyboard, plus embedder writes | **MiniPty** + **MiniPty.Console** |
| **4. Editor terminal** | **MiniPty.Terminal** `PtyTerminal` | Frontend keys → bridge → `WriteInputAsync` | **MiniPty** + **MiniPty.Terminal** |

Use case 3 adds no second output reader: [Console](console.md) only configures the host terminal and forwards stdin. Use case 4 does not use **MiniPty.Console**. Its push facade, flow control, and WebSocket bridge are in [Terminal](terminal.md).

## Backpressure

A PTY has backpressure. Each session reads output from spawn into a bounded buffer, and its single consumer drains it. When the buffer is full, reading stops, the OS buffer fills, and the child blocks. So callers must use `ReadOutputAsync`, `CompleteAsync`, or `PtyCapture.RunAsync`, or read `Output` continuously. Reading from spawn means early output is never stranded and arrives first.

**No thread per session.** On Windows, overlapped reads complete on MiniPty's own completion port, which one thread serves for every session. On Unix, one loop on the exit watcher's thread reads every non-blocking master (epoll on Linux, kqueue on macOS and FreeBSD). An idle session holds no thread and no buffer. A master that the loop cannot register (no epoll or kqueue, or a watch limit such as `fs.epoll.max_user_watches`) fails `Pty.Start` with `IOException`, because nothing else would read it.

**Inline reads on Unix.** A plain `ReadOutputAsync` consumer on Linux and macOS reads the master on its own thread while output keeps coming, so a flood wakes no other thread per chunk. While the child streams, a consumer off a UI thread also waits for the master before it parks: up to 200 μs on Linux, and up to 1 ms on macOS, with one more descriptor per such session. Small output, such as an echo, a log line, or on Linux up to 4 KiB, never starts that wait.

**Chunks.**

- `ReadOutputAsync` is bytes-only, decodes nothing, and drops nothing. One consumer per session. A second throws `InvalidOperationException` ([Output consumer exclusivity](lifecycle.md#output-consumer-exclusivity)).
- `PtyOutputChunk.Data` is valid until the next successful `MoveNextAsync`, or until disposal. Copy it to keep it. Enumeration allocates nothing per chunk.
- A chunk is all contiguous unread output, up to the end of the buffer. Each read is published at once, with no time window, because a window delays every echo by its length. A consumer that lags, such as a WebSocket that still sends, gets several reads as one chunk.
- **Windows joins bursts.** ConPTY sends a flood in pieces of about 256 B, and each piece woke a consumer on a pool thread. So `ReadOutputAsync` delivers a chunk in a burst once 8 KiB is unread, or about 1–2 ms after the read asked, by the bridges' rules ([Output frames](terminal.md#output-frames)). Output after idle, such as an echo, comes at once. The cost is an echo typed during a flood, which arrives under 1 ms later at the median. Unix does not join: a consumer there reads a flood on its own thread with no hand-off, and a joining reader would leave every read to the I/O loop at more CPU. The `Output` stream delivers each read everywhere.

**Bounds.**

- The buffer holds 16 KiB, plus on FreeBSD a read-ahead of up to about 23 KiB for output that an exiting child left. Reading stops while less than 4 KiB is free. These sizes are implementation details and may change.
- The capacity is not public API, because it is a tuning value. The contract is bounded, no-drop streaming in which the producer waits.
- Unread output that fills the buffer holds back the rest. Such a session may not reach end of output after exit until a consumer reads, and the consumer then gets all of it ([Drain, kill, and disposal](lifecycle.md#drain-kill-and-disposal)).
- `CompleteAsync` and `PtyCapture.RunAsync` grow with the output by design, up to `PtyCompleteOptions.MaxOutputBytes` ([Output limit](completion.md#output-limit)).

## Metrics

The output path runs on thresholds (the consumer's native wait, burst joining, the full buffer), and their costs show only as latency. MiniPty reports them on the `System.Diagnostics.Metrics` meter `MiniPty`, which OpenTelemetry (`AddMeter("MiniPty")`), `dotnet-counters monitor --counters MiniPty`, or a `MeterListener` collects.

| Instrument | Kind | Unit | Measures |
|---|---|---|---|
| `minipty.session.active` | Observable up-down counter | `{session}` | Sessions started and not yet disposed. |
| `minipty.session.start.duration` | Histogram | `s` | The time of a successful `Pty.Start`. |
| `minipty.session.start.failures` | Counter | `{failure}` | Failed starts, tagged `error.type`. A refused request is not counted: an `ArgumentException` for a caller mistake, also one found while the environment or command line is built, or a `PlatformNotSupportedException` (an unsupported OS, or `CommandLine` on Unix). |
| `minipty.output.bytes` | Counter | `By` | Output bytes read while the session was open. Reads after disposal are not counted. |
| `minipty.output.stall.duration` | Histogram | `s` | Each stop of reading on a full buffer that nobody drained. The child is blocked meanwhile. |
| `minipty.output.consumer_wait.duration` | Histogram | `s` | Each native wait of a consumer's thread for output (Unix, up to 200 μs on Linux and 1 ms on macOS). Stays at 0 for the bridges and for UI-thread consumers, which never wait. |

- **Names and units follow OpenTelemetry.** Names are dot-separated, durations are in seconds, and sizes are in bytes.
- **Free when nobody listens.** An instrument costs one `Enabled` check, with no timestamp and no allocation. Only the active-session count is always kept (an interlocked add), because a listener that attaches later must read the open sessions, not the starts since it attached.
- **No per-session tags.** Thousands of sessions keep one series per instrument. The one tag, `error.type`, has few values. The output path records no tags, so it allocates nothing with a listener.
- **A listener runs on MiniPty's threads.** Each measurement reaches a `MeterListener` synchronously, on the I/O loop, on an inline Unix consumer (possibly a UI thread), or on the caller of `Pty.Start`. A callback that blocks or takes a UI lock stalls every session's output, so the samples' listeners only add to interlocked totals. A listener that throws during a start makes `Pty.Start` throw, after it disposes the session.
- **Histograms advise bucket boundaries in seconds.** OpenTelemetry's default buckets are for milliseconds, and with them the Aspire dashboard showed a P50 of 5 s for stalls of about 0.1 s. `InstrumentAdvice` gives starts 0.5 ms to 10 s, stalls 100 μs to 30 s, and consumer waits 10 μs to 10 ms. An exporter that ignores advice needs a view with boundaries of its own.
- **One meter per load.** Each `AssemblyLoadContext` that loads MiniPty has its own `MiniPty` meter, which counts only its own sessions. A listener that matches by name gets all of them, so match a meter by identity to read one load.

## Caller Context

Asynchronous members never block the calling thread and never run library code on the caller's `SynchronizationContext`, so a UI thread can await them. Only the caller's own continuation resumes on its context, and only when the operation had to wait. `ConfigureAwait(false)` disables that, as usual.

| Member | Behavior on the caller's thread |
|---|---|
| `ReadOutputAsync`, `Output.ReadAsync` | Complete synchronously while output is buffered, else resume when output arrives. The Windows burst wait runs on a timer, never on the caller's thread. |
| `WaitForExitAsync` | Awaits the exit watcher's notification. |
| `CompleteAsync`, `PtyCapture.RunAsync` | Output is collected where it is read, not by a consumer task that starts after exit and could block a child with large output. The caller awaits the input write, exit, and end of output. |
| `DisposeAsync` | Returns at once, and completes when output reading has stopped. |
| `Output.Read`, `Input.Write` | Block, per the `Stream` contract. |
| `WriteInputAsync` | Completes at once when the terminal takes the bytes, else when the background write of the rest is done. No thread waits. |

**Yield budget.** Under a `SynchronizationContext` or a non-default `TaskScheduler`, after 8 ms of reads that all completed synchronously, the next such read completes once through that context, so the dispatcher runs its queue. Without it, a handler slower than the child always finds a chunk buffered and keeps the UI thread for the whole flood. The budget is per thread, not per consumer, because a dispatcher starves per thread and tabs share one UI thread.

**Input that waits.** The terminal holds back input when its input buffer is full: on Unix when the child has not read the tty queue, and on Windows when ConPTY has not read the 4 KiB input pipe, which it stops reading while unread output accumulates. A macOS tty in canonical mode holds back a write only while a complete line is queued, and drops bytes past 1,024 in a pending line, with the write still complete ([macOS line limit](../references/pty_crossplatform.md#unix-stdin-eof)).

Rejected shapes:

- **A thread-pool switch in place of `Task.Yield`.** It kept a pool hop and an allocation per read, and two parked pool workers per idle session.
- **`PipeReader` as the output API.** `ReadOnlySequence` and `AdvanceTo` are easy to misuse, and `FlushAsync` allocates. A byte buffer that delivers one contiguous chunk batches the same way, more simply.
- **`PIPE_NOWAIT` input writes with a retry.** Nothing signals when ConPTY reads input again, so the retry would poll.
- **A Windows input writer thread.** One per session is the cost that the output engines avoid, and a shared one stalls behind any blocked session.

## GUI Hosts

A desktop terminal control (WinUI, WPF, WinForms, Avalonia) can drive a session entirely from its UI thread, because of the [Caller Context](#caller-context) contract. The recommended shape:

| Concern | Pattern | Why |
|---|---|---|
| ConPTY (Windows) | Reference `Microsoft.Windows.Console.ConPTY`, set `ConPty = ConPtyLibrary.TryLoadFromApplicationDirectory()` for every session, and log `HasConsoleHost` and `FileVersion`. | The in-box ConPTY drops graphics and queries ([Out-of-band ConPTY](#out-of-band-conpty)). The call returns null on Unix and without the DLL, so one line works everywhere. `HasConsoleHost` false means the session silently runs on `conhost.exe`. |
| Output | `await foreach (var chunk in session.ReadOutputAsync())` on the UI thread, with an incremental `Decoder`. | A chunk can split a multi-byte sequence. The loop resumes on the dispatcher with no copy or marshaling, and the yield budget keeps the UI alive in a flood. |
| Push transports | `PtyTerminal` (**MiniPty.Terminal**). | Its handlers run on background threads, so marshal and copy retained bytes. |
| Input | `await session.WriteInputAsync(...)` from key handlers. | Never blocks the UI thread. |
| Layout | `session.Resize(...)` from size-changed events. | It clamps (a zero-sized window becomes 1x1) and never fails because of child exit. |
| Exit | `await session.WaitForExitAsync()` or `PtyTerminal.Completion`. | Holds no thread. Disposal before exit, as at a tab close, fails the wait with `ObjectDisposedException`, so a host that keeps such a wait catches it. |
| Tab close | `await session.DisposeAsync()`, or `Dispose()` if nothing can be awaited. | Neither blocks. On Unix, the shell gets `SIGHUP` and 1 s while the host runs. |
| App exit | In a shutdown step: `Kill(PtySignal.Hangup)`, then `await WaitForExitAsync(token)` with a timeout (catch `OperationCanceledException`), and `DisposeAsync()` in `finally` (or `await using`). With several tabs, send every hang-up first, then wait under one timeout. | Disposal's grace ends at process exit, so a hang-up and a wait first give the shell time to save its history. A session that is never disposed gets no kill at exit. If the close handler cannot await, dispose at once. On Windows, `Kill` terminates at once. |
| Many tabs | Nothing. | No session blocks a pool worker. An idle session holds no thread and no output buffer. |

Without a `SynchronizationContext`, a waiting `MoveNextAsync` resumes on the thread pool, so a host that blocks many pool workers delays it. [samples/WinUiTerminal](../../../samples/WinUiTerminal) (code-only WinUI 3, Windows) and [samples/AvaloniaTerminal](../../../samples/AvaloniaTerminal) (Windows, Linux, macOS) follow this table with no `Task.Run`, on one shared emulator core, [samples/TerminalEmulator](../../../samples/TerminalEmulator). Each has one window, so it disposes at once on close. Their lessons are in [gui_terminal_samples.md](../references/gui_terminal_samples.md).

## Lessons Learned

- **Detect and quote a batch file as `cmd.exe` sees it.** `CreateProcess` started `cmd.exe` for `script.cmd.` and `script.cmd\sub\..`, which `GetFullPathNameW` does not predict, and `cmd.exe` splits parameters on U+180E, which .NET does not count as white space. An injected `echo` can print `INJECTED"`, so an injection test must not match the exact line.
- **A search moved from the OS into MiniPty must copy the OS search and its failures.** When `CreateProcess` started the script, `cmd.exe` searched for it again from the child's directory and `PATH`, so another script could run. It reports a missing or locked script only in its output, so MiniPty fails those starts itself.
- **Check the host's Ctrl+C attribute before blaming ConPTY.** A host started from Git Bash ignores Ctrl+C, Windows passes that to every child, and a flooding child ignored a written `0x03` for 30 s. A Windows Ctrl+C test must run from a host that ignores Ctrl+C, or it cannot see this.
- **A probe must see what the code under test sees.** The in-box console host forwards by the child's input mode, so a probe varies that mode and writes text between sequences to check order. A `\\?\` path takes `/` literally, so a path probe uses the code's separators.
- **The in-box ConPTY cannot be made to act like the out-of-band one.** The flag bits 0x2, 0x4, 0x8, 0x10, and 0x18 changed no output, and its clear signal is reachable only through the undocumented `HPCON` layout. An empty `STARTUPINFO.lpTitle` is the one documented lever, but it would remove the title that in-box frontends show today, so MiniPty leaves it unset.
- **Resolve exports that older builds lack at run time, and test their effect.** A missing `ReleasePseudoConsole` silently keeps the slow drain. A latency bound failed under CPU load with the release in place, so the test requires a session to end on the pipe break.
- **ConPTY reads input only while it can write output.** With unread output, it stops reading input after about 4 KiB, and a synchronous write on a UI thread that runs the output loop deadlocks. So the Windows input pipe is overlapped.
- **Never block a caller's thread or a pool worker in a read.** A producer that started on the caller's captured context and then blocked in `ReadFile` or `read(2)` deadlocked a UI thread. Two parked workers per idle session starved the pool, whose minimum is the processor count: on an 8-core laptop, four tabs were enough.
- **On Windows, a flood costs thread-pool hand-offs, not reads.** ConPTY's pieces of about 256 B arrive with an empty pipe between them, so no reader can join them without a wait. Idle pool workers that spun for each wake took most of the CPU.
- **Coalescing waits need a deadline from the first read, on a precise clock.** A window per read held small writes until a buffer filled, up to about 150 ms on macOS. .NET timers follow the system tick (15.6 ms on Windows, 4 ms under a 250 Hz Linux kernel), so a 1 ms wait needs a high-resolution waitable timer on Windows (not `timeBeginPeriod`) and a precise wait timeout on Unix.
- **An idle Windows session waits with a zero-byte read.** The read completes when output arrives and leaves it in the pipe, so the session takes a buffer only then.
- **An I/O loop must yield, and must not spin.** A step that kept finding output livelocked a disposal during a flood, so a step stops after a bounded number of reads. A failed wait, or a hung-up master that reports hang-up whatever its interest, must not wake the loop again at once.
- **A descriptor must outlive every user.** `close(2)` does not interrupt a blocked `read` or `poll`, the number can be reused, and epoll keeps a registration until every duplicate closes. So the master is reference-counted.
- **`ArrayPool` caches per thread.** Arrays returned on varying threads are stranded in those caches. Buffers that cross threads come from free lists without thread affinity.
- **Allocation-free paths: every field and every exception counts.** One more field byte can add 8 bytes to every session, so rarely used state lives in objects created on first use. A caught `ObjectDisposedException` cost 330 B per out-of-band session, so MiniPty checks handle state instead.
- **Cancellation callbacks run newest first.** A kill registered beside `WaitAsync(token)` never ran, because the callback of `WaitAsync` resumed the waiter first and its cleanup removed the kill. So the waiter kills in its own cancellation handler. Writes on one token cancel newest first, so the write queue is doubly linked.
- **Completing a wait can throw from the captured context.** A stopped UI dispatcher whose `Post` throws crashed the process from an I/O thread. Output waits swallow that exception, because that continuation can never run. Task-based waits follow the BCL.
- **Read the terminal mode through the master, never the slave.** `tcgetattr` on the master works on Linux, macOS, and FreeBSD. A host that held the slave at child exit would delay end of output on Linux, and on FreeBSD the revoke would discard unread output ([FreeBSD](../references/pty_crossplatform.md#freebsd-fork--execve-experimental)).
- **Tests decide by state, not elapsed time.** Hosted runners woke a sleeping scripted reader 100–200 ms late, so sleep-paced transports need ten times the margin. A test that tells a quiet close from a forced end reads the pump's state.
- **Test caller-context behavior on a single-threaded `SynchronizationContext`.** On the pool a blocked caller is invisible, and one probe can pass between blocked slices. So measure the UI thread's time in callbacks over an idle window, and count busy pool workers.
