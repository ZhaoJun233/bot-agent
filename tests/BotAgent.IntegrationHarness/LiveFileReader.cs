using System.Diagnostics;
using System.Text;

namespace BotAgent.IntegrationHarness;

/// <summary>
/// Shared-mode reader for files that a live BotAgent.Headless process may concurrently append
/// or atomically replace. Retries only transient sharing/replace contention within a bounded
/// window; missing files, directories and persistent access errors still fail closed.
/// </summary>
internal static class LiveFileReader
{
    private const int WinErrorAccessDenied = 5;
    private const int WinErrorSharingViolation = 32;
    private const int WinErrorLockViolation = 33;
    private const int LinuxEAgain = 11;
    private const int MacEAgain = 35;

    public static string ReadText(string path, int timeoutMs = 2000)
    {
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return ReadOnce(path);
            }
            catch (IOException error) when (IsTransientSharingError(error) && deadline.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(15);
            }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()
                && !Directory.Exists(path)
                && deadline.ElapsedMilliseconds < timeoutMs)
            {
                Thread.Sleep(15);
            }
        }
    }

    public static bool TryReadText(string path, out string? content)
    {
        try
        {
            content = ReadOnce(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            content = null;
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            content = null;
            return false;
        }
        catch (IOException error) when (IsTransientSharingError(error))
        {
            content = null;
            return false;
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows() && !Directory.Exists(path))
        {
            content = null;
            return false;
        }
    }

    private static string ReadOnce(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static bool IsTransientSharingError(IOException error)
    {
        var code = error.HResult & 0xFFFF;
        return OperatingSystem.IsWindows()
            ? code is WinErrorSharingViolation or WinErrorLockViolation or WinErrorAccessDenied
            : code is LinuxEAgain or MacEAgain;
    }
}
