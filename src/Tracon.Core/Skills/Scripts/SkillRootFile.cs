using System.Text;

namespace Tracon;

/// <summary>Why a file under a skill root is not read.</summary>
internal enum SkillRootFileRefusal
{
    /// <summary>The file, or the final target of a link, does not exist or cannot be inspected.</summary>
    Missing,

    /// <summary>The file is empty, or is not a regular file (a FIFO, a device, a <c>/proc</c> entry).</summary>
    NotRegular,

    /// <summary>The file is larger than the limit.</summary>
    TooLarge,
}

/// <summary>
/// The one rule for reading a file under a skill root: the script runner reads a file
/// script through it, and the skill list reads a disk skill's scripts and resources
/// through it.
/// </summary>
/// <remarks>
/// The files ship with the deployment, but the process only reads them; it does not
/// trust them to be regular, small, or still there. A file the rule refuses is never
/// opened, and a file that changes between the check and the read is read at most one
/// byte past the limit, on a pool thread the caller can stop waiting for.
/// </remarks>
internal static class SkillRootFile
{
    /// <summary>
    /// Decides from a file's metadata, without opening it, whether it may be read.
    /// </summary>
    /// <param name="path">The file's full path.</param>
    /// <param name="maxBytes">The content limit.</param>
    /// <returns>The refusal, or <see langword="null"/> when the file may be read.</returns>
    /// <remarks>
    /// A link is followed to its final target. A FIFO, a device, and a <c>/proc</c>
    /// entry report a size of zero, and an empty file has nothing to show or run, so a
    /// size of zero is refused; opening a FIFO would block until a writer appears.
    /// </remarks>
    internal static SkillRootFileRefusal? Check(string path, int maxBytes)
    {
        FileInfo file;

        try
        {
            var start = new FileInfo(path);
            file = start.ResolveLinkTarget(returnFinalTarget: true) as FileInfo ?? start;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SkillRootFileRefusal.Missing;
        }

        if (!file.Exists)
        {
            return SkillRootFileRefusal.Missing;
        }

        if (file.Length == 0)
        {
            return SkillRootFileRefusal.NotRegular;
        }

        return file.Length > maxBytes ? SkillRootFileRefusal.TooLarge : null;
    }

    /// <summary>
    /// Reads a file, at most <paramref name="maxBytes"/> bytes, decoded as UTF-8 (a byte
    /// order mark selects another Unicode encoding).
    /// </summary>
    /// <param name="path">The file's full path.</param>
    /// <param name="maxBytes">The content limit.</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <returns>The text, or <see langword="null"/> when the file holds more than <paramref name="maxBytes"/> bytes.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled before the read finished.</exception>
    /// <remarks>
    /// The open and the read run on a pool thread: opening a FIFO blocks inside
    /// <c>open(2)</c>, before any token is looked at, and the caller must still be
    /// able to stop waiting. A read abandoned that way keeps its thread until the
    /// open returns; the metadata check makes that case a file replaced between
    /// the check and the read.
    /// </remarks>
    internal static async Task<string?> ReadBoundedAsync(string path, int maxBytes, CancellationToken cancellationToken)
    {
        var read = Task.Run(() => ReadFileAsync(path, maxBytes, cancellationToken), CancellationToken.None);

        try
        {
            return await read.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The abandoned read is observed so its late failure is not unobserved.
            _ = read.ContinueWith(
                static task => _ = task.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            throw;
        }
    }

    private static async Task<string?> ReadFileAsync(string path, int maxBytes, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.Open,
            Access = FileAccess.Read,
            Share = FileShare.Read,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
        });

        await using (stream.ConfigureAwait(false))
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];

            while (true)
            {
                // Never asks for more than one byte past the limit.
                var wanted = (int)Math.Min(chunk.Length, (long)maxBytes + 1 - buffer.Length);
                var count = await stream.ReadAsync(chunk.AsMemory(0, wanted), cancellationToken).ConfigureAwait(false);

                if (count == 0)
                {
                    break;
                }

                buffer.Write(chunk, 0, count);

                if (buffer.Length > maxBytes)
                {
                    return null;
                }
            }

            buffer.Position = 0;
            using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
