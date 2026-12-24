using System.Runtime.InteropServices;
using MiniPty.Internal;

namespace MiniPty.Tests;

/// <summary>
/// On macOS a start needs <c>minipty_spawn_helper</c> beside the native library. A single-file application that bundles
/// it extracts it without execute permission, which the library restores, and a helper it cannot use must fail the start
/// with the real <c>errno</c> and a message that names the helper.
/// </summary>
/// <remarks>
/// The native tests load a copy of the library from a directory of their own, because the library looks for the helper
/// beside itself and every other test in this process starts through the original.
/// </remarks>
public sealed partial class PtyMacHelperPermissionTests
{
    private const int ENOENT = 2;
    private const int EPERM = 1;
    private const uint UF_IMMUTABLE = 0x2;
    private const UnixFileMode Mode0644 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
    private const UnixFileMode AllExecute = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    [Test]
    public async Task ExtractedHelperBecomesExecutableForEveryoneWhoMayReadIt()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        using var copy = new LibraryCopy();
        File.SetUnixFileMode(copy.Helper, Mode0644);

        var (error, stage) = copy.Start();

        await Assert.That(error).IsEqualTo(0);
        await Assert.That(stage).IsEqualTo(0);
        await Assert.That(File.GetUnixFileMode(copy.Helper)).IsEqualTo(Mode0644 | AllExecute);
    }

    [Test]
    public async Task PrivateHelperBecomesExecutableForItsOwnerOnly()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        using var copy = new LibraryCopy();
        File.SetUnixFileMode(copy.Helper, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var (error, _) = copy.Start();

        await Assert.That(error).IsEqualTo(0);
        await Assert.That(File.GetUnixFileMode(copy.Helper))
            .IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The immutable flag makes chmod fail as it does for a file of another user, which a test cannot create.</summary>
    [Test]
    public async Task HelperWhoseModeCannotChangeFailsWithTheChmodError()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        using var copy = new LibraryCopy();
        File.SetUnixFileMode(copy.Helper, Mode0644);
        await Assert.That(chflags(copy.Helper, UF_IMMUTABLE)).IsEqualTo(0);
        try
        {
            var (error, stage) = copy.Start();

            await Assert.That(error).IsEqualTo(EPERM);
            await Assert.That(stage).IsEqualTo(UnixPtyBackend.StartStageHelper);
        }
        finally
        {
            // The directory cannot be deleted while the flag is set.
            chflags(copy.Helper, 0);
        }
    }

    [Test]
    public async Task MissingHelperFailsWithENOENT()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        using var copy = new LibraryCopy();
        File.Delete(copy.Helper);

        var (error, stage) = copy.Start();

        await Assert.That(error).IsEqualTo(ENOENT);
        await Assert.That(stage).IsEqualTo(UnixPtyBackend.StartStageHelper);
    }

    [Test]
    public async Task HelperFailureIsAnIOExceptionThatNamesTheHelper()
    {
        var exception = UnixPtyBackend.CreateStartException(
            new PtyStartInfo { FileName = "some-program" }, UnixPtyBackend.StartStageHelper, EPERM);

        await Assert.That(exception).IsTypeOf<IOException>();
        await Assert.That(exception.Message).Contains("minipty_spawn_helper");
        await Assert.That(exception.Message).Contains("errno 1)");
        await Assert.That(exception.Message).DoesNotContain("some-program");
    }

    [LibraryImport("libc", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int chflags(string path, uint flags);

    /// <summary>The native library and its helper, copied to a temporary directory and loaded from there.</summary>
    private sealed unsafe class LibraryCopy : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("minipty-helper-").FullName;
        private readonly nint _library;
        private readonly delegate* unmanaged<int*, void*, byte*, byte*, byte**, byte**, int*, int*, int*, int*, int> _forkPtyExec;

        public LibraryCopy()
        {
            const string libraryName = "libminipty_unix.dylib";
            const string helperName = "minipty_spawn_helper";
            var library = Path.Combine(_directory, libraryName);
            Helper = Path.Combine(_directory, helperName);
            File.Copy(Path.Combine(AppContext.BaseDirectory, libraryName), library);
            File.Copy(Path.Combine(AppContext.BaseDirectory, helperName), Helper);
            _library = NativeLibrary.Load(library);
            _forkPtyExec = (delegate* unmanaged<int*, void*, byte*, byte*, byte**, byte**, int*, int*, int*, int*, int>)
                NativeLibrary.GetExport(_library, "minipty_fork_pty_exec");
        }

        public string Helper { get; }

        /// <summary>Starts <c>/usr/bin/true</c> through this copy, reaps it, and returns the errno and the failed stage.</summary>
        public (int Error, int Stage) Start()
        {
            int master = -1, pid = -1, pidfd = -1, slave = -1, stage = 0;
            int error;
            fixed (byte* file = "/usr/bin/true\0"u8)
            {
                var argv = stackalloc byte*[2] { file, null };
                var envp = stackalloc byte*[1] { null };
                error = _forkPtyExec(&master, null, null, file, argv, envp, &pid, &pidfd, &slave, &stage);
            }

            if (error == 0)
            {
                UnixInterop.close(master);
                if (slave >= 0)
                    UnixInterop.close(slave);
                UnixInterop.waitpid(pid, out _, 0);
            }

            return (error, stage);
        }

        public void Dispose()
        {
            NativeLibrary.Free(_library);
            Directory.Delete(_directory, recursive: true);
        }
    }
}
