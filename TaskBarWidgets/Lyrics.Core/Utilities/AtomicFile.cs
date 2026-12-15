namespace TaskbarLyrics.Core.Utilities;

public static class AtomicFile
{
    // Resolve both paths once. Rename only within the destination directory,
    // even for a relative path or a concurrent change of working directory.
    public static void Write(string path, Action<Stream> write)
    {
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        WriteCore(path, temporaryPath, write);
    }

    internal static void WriteCore(string path, string temporaryPath, Action<Stream> write)
    {
        // A failed CreateNew gives us no ownership of the temporary path.
        var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.WriteThrough);
        try
        {
            write(stream);
            stream.Flush(flushToDisk: true);
            stream.Dispose();
            try
            {
                File.Move(temporaryPath, path, overwrite: true);
            }
            catch (Exception error) when (CanRetryReplace(error, path))
            {
                // Windows can briefly deny replacement just after a reader
                // closes. Retry only the rename, never the writer or a delete.
                Thread.Sleep(12);
                File.Move(temporaryPath, path, overwrite: true);
            }
        }
        catch
        {
            // Dispose can retry a failed buffered write. Preserve the original failure.
            try { stream.Dispose(); }
            catch (Exception exception)
            {
                Log.Warn($"Failed to close temporary file '{temporaryPath}': {exception.Message}");
            }

            try { File.Delete(temporaryPath); }
            catch (Exception exception)
            {
                Log.Warn($"Failed to remove temporary file '{temporaryPath}': {exception.Message}");
            }
            throw;
        }
    }

    private static bool CanRetryReplace(Exception error, string path)
    {
        if (!OperatingSystem.IsWindows() || error is not (IOException or UnauthorizedAccessException))
            return false;
        const int accessDenied = unchecked((int)0x80070005);
        const int sharingViolation = unchecked((int)0x80070020);
        const int lockViolation = unchecked((int)0x80070021);
        if (error.HResult is not (accessDenied or sharingViolation or lockViolation)) return false;
        const FileAttributes excluded = FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.ReadOnly;
        // Exception filters preserve the original exception if the target vanished.
        return (File.GetAttributes(path) & excluded) == 0;
    }
}
