using System.IO;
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
    public async Task Only_changed_files_are_replaced(CancellationToken cancellationToken)
    {
        DirectoryInfo directory = System.IO.Directory.CreateTempSubdirectory();
        try
        {
            string path = System.IO.Path.Combine(directory.FullName, "file.txt");
            await System.IO.File.WriteAllTextAsync(path, "abc ABC abc", cancellationToken);
            await Assert.That(await _util.ReplaceString(directory.FullName, "*.txt", "abc", "abc", false, cancellationToken)).IsFalse();
            await Assert.That(await _util.ReplaceString(directory.FullName, "*.txt", "abc", "xy", false, cancellationToken)).IsTrue();
            await Assert.That(await _util.ReplaceString(directory.FullName, "*.txt", "abc", "xy", false, cancellationToken)).IsFalse();
            await Assert.That(await System.IO.File.ReadAllTextAsync(path, cancellationToken)).IsEqualTo("xy ABC xy");
            await Assert.That(directory.GetFiles().Length).IsEqualTo(1);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Test]
    public async Task Large_replacements_preserve_ordinal_semantics_and_utf8_boundaries(CancellationToken cancellationToken)
    {
        DirectoryInfo directory = System.IO.Directory.CreateTempSubdirectory();
        try
        {
            string path = System.IO.Path.Combine(directory.FullName, "content.txt");
            string source = new string('a', 16383) + "\U0001F680" + new string('x', 90001) + "end";
            foreach ((string target, string replacement) in new[]
                     {
                         ("x", "y"), ("xx", ""), ("end", new string('b', 70000)), ("\uDE80", "\uDE81!"), ("a", "ab")
                     })
            {
                await System.IO.File.WriteAllTextAsync(path, source, cancellationToken);
                bool changed = await _util.ReplaceString(directory.FullName, "*.txt", target, replacement, false, cancellationToken);
                await Assert.That(changed).IsTrue();
                byte[] actual = await System.IO.File.ReadAllBytesAsync(path, cancellationToken);
                byte[] expected = System.Text.Encoding.UTF8.GetBytes(source.Replace(target, replacement, System.StringComparison.Ordinal));
                await Assert.That(System.MemoryExtensions.SequenceEqual<byte>(actual, expected)).IsTrue();
                await Assert.That(directory.GetFiles().Length).IsEqualTo(1);
            }
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
