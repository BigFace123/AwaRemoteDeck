using System.Text;
using RemoteDeck.FileTransfer;
using Xunit;

namespace RemoteDeck.FileTransfer.Tests;

public sealed class FileTransferTests {
    [Theory]
    [InlineData("../../../etc/passwd")]
    [InlineData("..\\..\\Windows\\System32\\cmd.exe")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\win.ini")]
    [InlineData("\\\\server\\share\\file.txt")]
    [InlineData("foo\0bar.txt")]
    [InlineData("CON.txt")]
    public void SafePathValidator_RejectsUnsafePaths(string relative) {
        string root = Path.Combine(Path.GetTempPath(), "rd-safe-root");
        bool ok = SafePathValidator.TryResolveSafePath(root, relative, out _, out _);
        Assert.False(ok);
    }

    [Fact]
    public void SafePathValidator_AcceptsNormalRelativePath() {
        string root = Path.Combine(Path.GetTempPath(), "rd-safe-root");
        bool ok = SafePathValidator.TryResolveSafePath(root, "sub/report.pdf", out string full, out _);
        Assert.True(ok);
        Assert.StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar, full);
    }

    [Fact]
    public async Task ResumableFileWriter_RejectsResumeWhenHashChanges() {
        string dir = Path.Combine(Path.GetTempPath(), "rd-ft-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try {
            string target = Path.Combine(dir, "sample.txt");
            byte[] part1 = Encoding.UTF8.GetBytes("hello ");

            await using (var writer = ResumableFileWriter.Open(target, "tx-1", 11, "aaa111", ConflictAction.Overwrite, out _)) {
                await writer.WriteChunkAsync(0, part1);
            }

            Assert.True(ResumableFileWriter.CanResume(target, "tx-1", 11, "aaa111", out long offset));
            Assert.Equal(part1.Length, offset);

            // Different hash must refuse resume.
            Assert.False(ResumableFileWriter.CanResume(target, "tx-1", 11, "bbb222", out _));
            Assert.Throws<InvalidOperationException>(() =>
                ResumableFileWriter.Open(target, "tx-1", 11, "bbb222", ConflictAction.Resume, out _));
        } finally {
            Directory.Delete(dir, recursive: true);
        }
    }
}
