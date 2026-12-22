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
                    if (!await ReplaceFile(file, targetString, replacementString ?? string.Empty, cancellationToken).NoSync())
                        continue;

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

    private async ValueTask<bool> ReplaceFile(string file, string target, string replacement, CancellationToken cancellationToken)
    {
        char[]? chars = null;
        try
        {
            ReadOnlyMemory<char> content;
            if (_fileUtil is Soenneker.Utils.File.FileUtil)
            {
                using FileStream stream = _fileUtil.OpenRead(file);
                // Bound pool retention and leave BOM detection for other encodings to StreamReader.
                if (stream.CanSeek && stream.Length is > 0 and <= 4 * 1024 * 1024 and var size)
                {
                    int length = (int)size;
                    byte[] bytes = ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        int read = await RandomAccess.ReadAsync(stream.SafeFileHandle, bytes.AsMemory(0, length), 0, cancellationToken).NoSync();
                        if (read == length && stream.Length == size && bytes[0] is not (0xFF or 0xFE or 0x00))
                        {
                            int offset = bytes.AsSpan(0, read).StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
                            chars = ArrayPool<char>.Shared.Rent(read);
                            int count = _utf8.GetChars(bytes.AsSpan(offset, read - offset), chars);
                            content = chars.AsMemory(0, count);
                        }
                        else
                            content = await ReadText(stream, cancellationToken).NoSync();
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(bytes);
                    }
                }
                else
                    content = await ReadText(stream, cancellationToken).NoSync();
            }
            else
                content = (await _fileUtil.Read(file, true, cancellationToken).NoSync()).AsMemory();

            int first = content.Span.IndexOf(target.AsSpan(), StringComparison.Ordinal);
            if (first < 0)
                return false;

            if (content.Length >= _streamThreshold)
            {
                await WriteLargeFile(file, content, first, target, replacement, cancellationToken).NoSync();
                return true;
            }

            string updatedContent = chars is null
                ? content.ToString().Replace(target, replacement, StringComparison.Ordinal)
                : ReplaceBuffered(content, first, target, replacement);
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

            return true;
        }
        finally
        {
            if (chars is not null)
                ArrayPool<char>.Shared.Return(chars);
        }
    }

    private static string ReplaceBuffered(ReadOnlyMemory<char> content, int first, string target, string replacement)
    {
        ReadOnlySpan<char> suffix = content.Span[(first + target.Length)..];
        if (suffix.IndexOf(target.AsSpan()) < 0)
            return string.Concat(content.Span[..first], replacement.AsSpan(), suffix);

        // Only a change in width requires counting non-overlapping matches before allocating the result.
        int delta = replacement.Length - target.Length;
        int length = delta == 0 ? content.Length : checked(content.Length + (1 + suffix.Count(target.AsSpan())) * delta);

        return string.Create(length, (content, first, target, replacement), static (destination, state) =>
        {
            ReadOnlySpan<char> source = state.content.Span;
            if (state.target.Length == 1 && state.replacement.Length == 1)
            {
                source.Replace(destination, state.target[0], state.replacement[0]);
                return;
            }

            int match = state.first;
            do
            {
                source[..match].CopyTo(destination);
                state.replacement.AsSpan().CopyTo(destination[match..]);
                destination = destination[(match + state.replacement.Length)..];
                source = source[(match + state.target.Length)..];
                match = source.IndexOf(state.target.AsSpan());
            } while (match >= 0);

            source.CopyTo(destination);
        });
    }

    private static async ValueTask<ReadOnlyMemory<char>> ReadText(FileStream stream, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream);
        return (await reader.ReadToEndAsync(cancellationToken).NoSync()).AsMemory();
    }

    private ValueTask WriteLargeFile(string file, ReadOnlyMemory<char> content, int first, string target, string replacement, CancellationToken cancellationToken)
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
                        content.Span.Slice(offset, count).Replace(buffer, target[0], replacement[0]);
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
                        await WriteChunk(stream, encoder, content.Slice(start, length), bytes, false, ct).NoSync();
                        await WriteChunk(stream, encoder, replacement.AsMemory(), bytes, false, ct).NoSync();
                    }
                    else
                    {
                        content.Span.Slice(start, length).CopyTo(buffer.AsSpan(used));
                        used += length;
                        replacement.AsSpan().CopyTo(buffer.AsSpan(used));
                        used += replacement.Length;
                    }

                    start = match + target.Length;
                    int next = content.Span[start..].IndexOf(target.AsSpan(), StringComparison.Ordinal);
                    match = next < 0 ? -1 : start + next;
                } while (match >= 0);

                if (used != 0)
                    await WriteChunk(stream, encoder, buffer.AsMemory(0, used), bytes, false, ct).NoSync();

                await WriteChunk(stream, encoder, content[start..], bytes, true, ct).NoSync();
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
