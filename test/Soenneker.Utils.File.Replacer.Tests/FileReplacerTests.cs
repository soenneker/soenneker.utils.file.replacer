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
}
