using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Utils.File.Replacer.Abstract;
using Soenneker.Tests.HostedUnit;

namespace Soenneker.Utils.File.Replacer.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class FileReplacerTests : HostedUnitTest
{
    private readonly IFileReplacer _util;

    public FileReplacerTests(Host host) : base(host)
    {
        _util = Resolve<IFileReplacer>(true);
    }

    [Test]
    public async Task Buffered_replacements_use_non_overlapping_matches(CancellationToken cancellationToken)
    {
        var directory = new DirectoryInfo(await Resolve<IDirectoryUtil>(true).CreateTempDirectory(cancellationToken));
        try
        {
            string path = System.IO.Path.Combine(directory.FullName, "file.txt");
            const string source = "aaaaa\U0001F680aaaa";
            foreach ((string target, string replacement) in new[] { ("a", "b"), ("aa", ""), ("aa", "xy"), ("aa", "aaa"), (source, "") })
            {
                await System.IO.File.WriteAllTextAsync(path, source, Encoding.UTF8, cancellationToken);
                await Assert.That(await _util.ReplaceString(directory.FullName, "*.txt", target, replacement, false, cancellationToken)).IsTrue();
                await Assert.That(await Resolve<IFileUtil>(true).Read(path, cancellationToken: cancellationToken)).IsEqualTo(source.Replace(target, replacement));
            }
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(directory.FullName);
        }
    }

    [Test]
    public async Task Only_changed_files_are_replaced(CancellationToken cancellationToken)
    {
        var directory = new DirectoryInfo(await Resolve<IDirectoryUtil>(true).CreateTempDirectory(cancellationToken));
        try
        {
            string path = System.IO.Path.Combine(directory.FullName, "file.txt");
            await Resolve<IFileUtil>(true).Write(path, "abc ABC abc", cancellationToken: cancellationToken);
            await Assert.That(await _util.ReplaceString(directory.FullName, "*.txt", "abc", "abc", false, cancellationToken)).IsFalse();
            await Assert.That(await _util.ReplaceString(directory.FullName, "*.txt", "abc", "xy", false, cancellationToken)).IsTrue();
            await Assert.That(await _util.ReplaceString(directory.FullName, "*.txt", "abc", "xy", false, cancellationToken)).IsFalse();
            await Assert.That(await Resolve<IFileUtil>(true).Read(path, cancellationToken: cancellationToken)).IsEqualTo("xy ABC xy");
            await Assert.That(directory.GetFiles().Length).IsEqualTo(1);
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(directory.FullName);
        }
    }

    [Test]
    public async Task Large_replacements_preserve_ordinal_semantics_and_utf8_boundaries(CancellationToken cancellationToken)
    {
        var directory = new DirectoryInfo(await Resolve<IDirectoryUtil>(true).CreateTempDirectory(cancellationToken));
        try
        {
            string path = System.IO.Path.Combine(directory.FullName, "content.txt");
            string source = new string('a', 16383) + "\U0001F680" + new string('x', 90001) + "end";
            foreach ((string target, string replacement) in new[]
                     {
                         ("x", "y"), ("xx", ""), ("end", new string('b', 70000)), ("\uDE80", "\uDE81!"), ("a", "ab")
                     })
            {
                await Resolve<IFileUtil>(true).Write(path, source, cancellationToken: cancellationToken);
                bool changed = await _util.ReplaceString(directory.FullName, "*.txt", target, replacement, false, cancellationToken);
                await Assert.That(changed).IsTrue();
                byte[] actual = await Resolve<IFileUtil>(true).ReadToBytes(path, cancellationToken: cancellationToken);
                byte[] expected = System.Text.Encoding.UTF8.GetBytes(source.Replace(target, replacement, System.StringComparison.Ordinal));
                await Assert.That(System.MemoryExtensions.SequenceEqual<byte>(actual, expected)).IsTrue();
                await Assert.That(directory.GetFiles().Length).IsEqualTo(1);
            }
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(directory.FullName);
        }
    }

    [Test]
    public async Task Preserves_unmatched_bytes_and_decodes_changed_files(CancellationToken cancellationToken)
    {
        var directory = new DirectoryInfo(await Resolve<IDirectoryUtil>(true).CreateTempDirectory(cancellationToken));
        try
        {
            string path = System.IO.Path.Combine(directory.FullName, "input.txt");
            foreach (Encoding encoding in new Encoding[] { Encoding.UTF8, Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32 })
            {
                string input = new string('a', 42_000) + "🙂target";
                await System.IO.File.WriteAllTextAsync(path, input, encoding, cancellationToken);
                byte[] before = await Resolve<IFileUtil>(true).ReadToBytes(path, cancellationToken: cancellationToken);
                await Assert.That(await _util.ReplaceString(directory.FullName, "*", "absent", "", false, cancellationToken)).IsFalse();
                await Assert.That(await Resolve<IFileUtil>(true).ReadToBytes(path, cancellationToken: cancellationToken)).IsEquivalentTo(before);
                await Assert.That(await _util.ReplaceString(directory.FullName, "*", "target", "é", false, cancellationToken)).IsTrue();
                await Assert.That(await Resolve<IFileUtil>(true).Read(path, cancellationToken: cancellationToken)).IsEqualTo(input.Replace("target", "é"));
            }

            await Resolve<IFileUtil>(true).Write(path, [0xEF, 0xBB, 0xBF, 0xC3, 0x78], cancellationToken: cancellationToken);
            await Assert.That(await _util.ReplaceString(directory.FullName, "*", "x", "y", false, cancellationToken)).IsTrue();
            await Assert.That(await Resolve<IFileUtil>(true).Read(path, cancellationToken: cancellationToken)).IsEqualTo("\uFFFDy");
            await Assert.That(directory.GetFiles().Length).IsEqualTo(1);
        }
        finally
        {
            await Resolve<IDirectoryUtil>(true).Delete(directory.FullName);
        }
    }
}
