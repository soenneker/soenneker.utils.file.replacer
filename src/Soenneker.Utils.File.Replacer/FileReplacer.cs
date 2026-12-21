using Microsoft.Extensions.Logging;
using Soenneker.Extensions.Task;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.File.Replacer.Abstract;
using Soenneker.Utils.File.Replacer.Utils;
using System;
using System.IO;
using System.Buffers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Extensions.String;
using Soenneker.Extensions.ValueTask;

namespace Soenneker.Utils.File.Replacer;

/// <inheritdoc cref="IFileReplacer"/>
public sealed class FileReplacer : IFileReplacer
{
    // Avoid materializing another large string when the input approaches the large object heap threshold.
    private const int _streamThreshold = 42_000;
    private static readonly Encoding _utf8 = new UTF8Encoding(false);
    private static readonly EnumerationOptions _topLevel = new()
    {
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private static readonly EnumerationOptions _recursive = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    private readonly ILogger<FileReplacer> _logger;
    private readonly IFileUtil _fileUtil;
    private readonly IDirectoryUtil _directoryUtil;

    public FileReplacer(ILogger<FileReplacer> logger, IFileUtil fileUtil, IDirectoryUtil directoryUtil)
    {
        _logger = logger;
        _fileUtil = fileUtil;
        _directoryUtil = directoryUtil;
    }

    public async ValueTask<bool> ReplaceString(string directoryPath, string searchPattern, string targetString, string replacementString,
        bool includeSubdirectories = true, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(directoryPath) || !(await _directoryUtil.Exists(directoryPath, cancellationToken)))
        {
            Log.DirectoryDoesNotExist(_logger, directoryPath);
            return false;
        }

        if (targetString.IsNullOrEmpty() || targetString == replacementString)
            return false;

        if (searchPattern.IsNullOrEmpty())
            searchPattern = "*";

        var madeChanges = false;

        try
        {
            EnumerationOptions options = includeSubdirectories ? _recursive : _topLevel;

            foreach (string file in System.IO.Directory.EnumerateFiles(directoryPath, searchPattern, options))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    string content = await _fileUtil.Read(file, true, cancellationToken)
                                                    .NoSync();

                    if (content.Length >= _streamThreshold)
                    {
                        int first = content.IndexOf(targetString, StringComparison.Ordinal);
                        if (first < 0)
                            continue;

                        await WriteLargeFile(file, content, first, targetString, replacementString ?? string.Empty, cancellationToken).NoSync();
                    }
                    else
                    {
                        string updatedContent = content.Replace(targetString, replacementString, StringComparison.Ordinal);
                        if (ReferenceEquals(content, updatedContent))
                            continue;

                        string temporaryPath = $"{file}.{Guid.NewGuid():N}.tmp";

                        try
                        {
                            await _fileUtil.Write(temporaryPath, updatedContent, true, cancellationToken)
                                           .NoSync();
                            await _fileUtil.Move(temporaryPath, file, log: false, cancellationToken)
                                           .NoSync();
                        }
                        catch
                        {
                            await _fileUtil.Delete(temporaryPath, log: false, cancellationToken: CancellationToken.None)
                                           .NoSync();
                            throw;
                        }
                    }

                    madeChanges = true;
                    Log.UpdatedFile(_logger, file);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Log.FailedToProcessFile(_logger, ex, file);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.FailedToEnumerate(_logger, ex, directoryPath, searchPattern);
        }

        return madeChanges;
    }

    private ValueTask WriteLargeFile(string file, string content, int first, string target, string replacement, CancellationToken cancellationToken)
    {
        return _fileUtil.WriteAtomically(file, async (stream, ct) =>
        {
            Encoder encoder = _utf8.GetEncoder();
            char[] buffer = ArrayPool<char>.Shared.Rent(16 * 1024);
            byte[]? bytes = null;
            try
            {
                bytes = ArrayPool<byte>.Shared.Rent(64 * 1024);
                if (target.Length == 1 && replacement.Length == 1)
                {
                    for (int offset = 0; offset < content.Length;)
                    {
                        int count = Math.Min(buffer.Length, content.Length - offset);
                        content.AsSpan(offset, count).Replace(buffer, target[0], replacement[0]);
                        await WriteChunk(stream, encoder, buffer.AsMemory(0, count), bytes, offset + count == content.Length, ct).NoSync();
                        offset += count;
                    }

                    return;
                }

                int used = 0;
                int start = 0;
                int match = first;
                do
                {
                    int length = match - start;
                    long required = (long)length + replacement.Length;
                    if (used != 0 && required > buffer.Length - used)
                    {
                        await WriteChunk(stream, encoder, buffer.AsMemory(0, used), bytes, false, ct).NoSync();
                        used = 0;
                    }

                    if (required > buffer.Length)
                    {
                        await WriteChunk(stream, encoder, content.AsMemory(start, length), bytes, false, ct).NoSync();
                        await WriteChunk(stream, encoder, replacement.AsMemory(), bytes, false, ct).NoSync();
                    }
                    else
                    {
                        content.AsSpan(start, length).CopyTo(buffer.AsSpan(used));
                        used += length;
                        replacement.AsSpan().CopyTo(buffer.AsSpan(used));
                        used += replacement.Length;
                    }

                    start = match + target.Length;
                    match = content.IndexOf(target, start, StringComparison.Ordinal);
                } while (match >= 0);

                if (used != 0)
                    await WriteChunk(stream, encoder, buffer.AsMemory(0, used), bytes, false, ct).NoSync();

                await WriteChunk(stream, encoder, content.AsMemory(start), bytes, true, ct).NoSync();
            }
            finally
            {
                if (bytes is not null)
                    ArrayPool<byte>.Shared.Return(bytes);
                ArrayPool<char>.Shared.Return(buffer);
            }
        }, log: true, cancellationToken);
    }

    private static async ValueTask WriteChunk(Stream stream, Encoder encoder, ReadOnlyMemory<char> chars, byte[] bytes, bool flush, CancellationToken ct)
    {
        // A surrogate pair may span two replacements or two buffers.
        bool completed;
        do
        {
            encoder.Convert(chars.Span, bytes, flush, out int consumed, out int written, out completed);
            if (written != 0)
                await stream.WriteAsync(bytes.AsMemory(0, written), ct).NoSync();

            chars = chars[consumed..];
        } while (!completed);
    }
}
