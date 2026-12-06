using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// The File dial widget: every part off by default and decided by the asking widget, ids instead of paths, listings, previews,
/// and what "open" and "run" refuse. Nothing here starts a real process: the tests record what would have been started.
/// </summary>
public sealed class FileBrowserTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phonebox-files-" + Guid.NewGuid().ToString("N"));
    private string Tree => Path.Combine(_dir, "tree");
    private readonly List<ProcessStartInfo> _started = [];

    public FileBrowserTests() => Directory.CreateDirectory(Tree);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    /// <summary>A config with the widget "p/w" of <paramref name="type"/> and the given options (a JSON object body, no braces).</summary>
    private ConfigStore Config(string options, string type = "filedial")
    {
        var path = Path.Combine(_dir, "config-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path,
            $$$"""{"pages":[{"id":"p","title":"P","enabled":true,"widgets":[{"id":"w","type":"{{{type}}}","x":0,"y":0,"w":6,"h":4,"options":{{{{options}}}}}]}]}""");
        return new ConfigStore(path);
    }

    private FileBrowser Browser(ConfigStore config, Func<long>? clock = null) =>
        new(config, NullLogger<FileBrowser>.Instance)
        {
            Roots = () => [("Tree", Tree)], Clock = clock ?? (() => Environment.TickCount64), StartProcess = _started.Add,
        };

    private const string AllOn = "\"browse\":true,\"allowPreview\":true,\"allowOpen\":true,\"allowExecute\":true";

    private string Write(string name, string text = "x")
    {
        var path = Path.Combine(Tree, name);
        File.WriteAllText(path, text);
        return path;
    }

    /// <summary>The id the browser handed out for the entry called <paramref name="name"/> in the folder with <paramref name="folderId"/>.</summary>
    private static string IdOf(FileBrowser b, string? folderId, string name)
    {
        var (listing, error) = b.List(null, "p/w", folderId, 0);
        Assert.Null(error);
        return listing!.Entries.Single(e => e.Name == name).Id;
    }

    private string TreeId(FileBrowser b) => IdOf(b, null, "Tree");

    // ---------------------------------------------------------------- off by default, per widget

    [Fact]
    public void NothingIsListedUntilTheWidgetAllowsIt()
    {
        var b = Browser(Config(""));
        Assert.Equal("off", b.List(null, "p/w", null, 0).Error?.Code);
        Assert.Equal("previewoff", b.Preview(null, "p/w", "x").Error?.Code);
        Assert.Equal("openoff", b.Open(null, "p/w", "x")?.Code);
        Assert.Equal("executeoff", b.Execute(null, "p/w", "x")?.Code);
        Assert.Empty(_started);
    }

    [Fact]
    public void ARequestMustNameAFileDialWidgetOnAShownPage()
    {
        var b = Browser(Config(AllOn));
        Assert.Equal("nowidget", b.List(null, null, null, 0).Error?.Code);
        Assert.Equal("nowidget", b.List(null, "p/other", null, 0).Error?.Code);
        Assert.Equal("nowidget", b.List(null, "nope/w", null, 0).Error?.Code);
        // a widget of another type with the same options does not count
        var clock = Browser(Config(AllOn, type: "clock"));
        Assert.Equal("nowidget", clock.List(null, "p/w", null, 0).Error?.Code);
    }

    [Fact]
    public void EachPartHasItsOwnSwitch()
    {
        var file = Write("note.txt", "hello");
        var b = Browser(Config("\"browse\":true"));
        var id = IdOf(b, TreeId(b), "note.txt");
        Assert.Equal("previewoff", b.Preview(null, "p/w", id).Error?.Code);
        Assert.Equal("openoff", b.Open(null, "p/w", id)?.Code);
        Assert.Equal("executeoff", b.Execute(null, "p/w", id)?.Code);
        Assert.True(File.Exists(file));
        Assert.Empty(_started);
    }

    // ---------------------------------------------------------------- ids, never paths

    [Fact]
    public void TheStartingListGivesIdsThatAreNotPaths()
    {
        var b = Browser(Config(AllOn));
        var (listing, error) = b.List(null, "p/w", null, 0);
        Assert.Null(error);
        Assert.True(listing!.Root);
        var entry = Assert.Single(listing.Entries);
        Assert.Equal("Tree", entry.Name);
        Assert.Equal(24, entry.Id.Length);
        Assert.DoesNotContain(Path.DirectorySeparatorChar, entry.Id);
        Assert.DoesNotContain("phonebox", entry.Id);
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../..")]
    [InlineData("/")]
    [InlineData("/etc")]
    [InlineData("C:\\Windows")]
    [InlineData("0000000000000000000000000")]
    public void APathOrAnIdTheAgentDidNotGiveIsGone(string id)
    {
        var b = Browser(Config(AllOn));
        Assert.Equal("gone", b.List(null, "p/w", id, 0).Error?.Code);
        Assert.Equal("gone", b.Preview(null, "p/w", id).Error?.Code);
        Assert.Equal("gone", b.Open(null, "p/w", id)?.Code);
        Assert.Equal("gone", b.Execute(null, "p/w", id)?.Code);
        Assert.Empty(_started);
    }

    [Fact]
    public void TheSameFolderKeepsItsIdAndAFileIsNotAFolder()
    {
        Write("a.txt");
        var b = Browser(Config(AllOn));
        var first = TreeId(b);
        Assert.Equal(first, TreeId(b));
        var file = IdOf(b, first, "a.txt");
        Assert.Equal("gone", b.List(null, "p/w", file, 0).Error?.Code);
    }

    // ---------------------------------------------------------------- listing

    [Fact]
    public void FoldersComeFirstThenNamesAndTheTreeCanBeWalkedDown()
    {
        Directory.CreateDirectory(Path.Combine(Tree, "zeta"));
        Directory.CreateDirectory(Path.Combine(Tree, "alpha", "deep", "deeper"));
        Write("b.txt", "bb");
        Write("A.txt", "a");
        var b = Browser(Config(AllOn));
        var (listing, _) = b.List(null, "p/w", TreeId(b), 0);
        Assert.Equal(["alpha", "zeta", "A.txt", "b.txt"], listing!.Entries.Select(e => e.Name).ToArray());
        Assert.Equal([true, true, false, false], listing.Entries.Select(e => e.Dir).ToArray());
        Assert.Equal(2, listing.Entries.Single(e => e.Name == "b.txt").Size);
        var alpha = listing.Entries[0].Id;
        var deep = IdOf(b, alpha, "deep");
        var deeper = IdOf(b, deep, "deeper");
        var (end, error) = b.List(null, "p/w", deeper, 0); // the end of the tree: an empty folder
        Assert.Null(error);
        Assert.Empty(end!.Entries);
    }

    [Fact]
    public void LongFoldersComeInPages()
    {
        for (var i = 0; i < FileBrowser.PageSize + 5; i++) Write($"f{i:D4}.txt");
        var b = Browser(Config(AllOn));
        var id = TreeId(b);
        var (first, _) = b.List(null, "p/w", id, 0);
        Assert.Equal(FileBrowser.PageSize, first!.Entries.Count);
        Assert.Equal(FileBrowser.PageSize + 5, first.Total);
        var (second, _) = b.List(null, "p/w", id, FileBrowser.PageSize);
        Assert.Equal(5, second!.Entries.Count);
        Assert.Equal("f0200.txt", second.Entries[0].Name);
    }

    [Fact]
    public void HiddenEntriesAreSkippedUnlessTheWidgetShowsThem()
    {
        if (OperatingSystem.IsWindows()) return; // a dot is only "hidden" on Linux and macOS
        Write(".secret");
        Write("plain.txt");
        var hidden = Browser(Config(AllOn));
        Assert.Equal(["plain.txt"], hidden.List(null, "p/w", TreeId(hidden), 0).Listing!.Entries.Select(e => e.Name).ToArray());
        var shown = Browser(Config(AllOn + ",\"showHidden\":true"));
        Assert.Equal([".secret", "plain.txt"], shown.List(null, "p/w", TreeId(shown), 0).Listing!.Entries.Select(e => e.Name).ToArray());
    }

    [Fact]
    public void AFolderThatIsGoneAfterListingIsGone()
    {
        var sub = Path.Combine(Tree, "later");
        Directory.CreateDirectory(sub);
        var b = Browser(Config(AllOn));
        var id = IdOf(b, TreeId(b), "later");
        Directory.Delete(sub);
        Assert.Equal("gone", b.List(null, "p/w", id, 0).Error?.Code);
    }

    // ---------------------------------------------------------------- reading a file

    [Fact]
    public void AFileCanBeReadAsTextOrAPictureOnlyWithTheOption()
    {
        Write("note.txt", "hello world");
        File.WriteAllBytes(Path.Combine(Tree, "pic.png"), [1, 2, 3, 4]);
        Write("thing.bin", "x");
        var b = Browser(Config(AllOn));
        var folder = TreeId(b);
        var text = b.Preview(null, "p/w", IdOf(b, folder, "note.txt")).Preview!;
        Assert.Equal(("text", "hello world", false), (text.Kind, text.Text, text.Truncated));
        var pic = b.Preview(null, "p/w", IdOf(b, folder, "pic.png")).Preview!;
        Assert.Equal(("image", "image/png"), (pic.Kind, pic.Mime));
        Assert.Equal(Convert.ToBase64String([1, 2, 3, 4]), pic.Data);
        var other = b.Preview(null, "p/w", IdOf(b, folder, "thing.bin")).Preview!;
        Assert.Equal("none", other.Kind);
        Assert.Null(other.Text);
        Assert.Null(other.Data);
    }

    [Fact]
    public void ABigTextFileIsCutAndABinaryOneIsRefused()
    {
        Write("big.log", new string('a', FileBrowser.MaxTextBytes + 100));
        File.WriteAllBytes(Path.Combine(Tree, "bin.txt"), [65, 0, 66]);
        var b = Browser(Config(AllOn));
        var folder = TreeId(b);
        var big = b.Preview(null, "p/w", IdOf(b, folder, "big.log")).Preview!;
        Assert.True(big.Truncated);
        Assert.Equal(FileBrowser.MaxTextBytes, big.Text!.Length);
        Assert.Equal("unsupported", b.Preview(null, "p/w", IdOf(b, folder, "bin.txt")).Error?.Code);
    }

    [Fact]
    public void ABigPictureIsNotSent()
    {
        File.WriteAllBytes(Path.Combine(Tree, "huge.jpg"), new byte[FileBrowser.MaxImageBytes + 1]);
        var b = Browser(Config(AllOn));
        var pic = b.Preview(null, "p/w", IdOf(b, TreeId(b), "huge.jpg")).Preview!;
        Assert.True(pic.Truncated);
        Assert.Null(pic.Data);
    }

    // ---------------------------------------------------------------- open

    [Fact]
    public void OpenHandsADocumentToTheSystemAndRefusesPrograms()
    {
        Write("doc.txt");
        Write("tool.sh");
        Write("setup.exe");
        Write("run.py");
        var b = Browser(Config(AllOn));
        var folder = TreeId(b);
        foreach (var name in new[] { "tool.sh", "setup.exe", "run.py" })
            Assert.Equal("program", b.Open(null, "p/w", IdOf(b, folder, name))?.Code);
        Assert.Empty(_started);
        Assert.Null(b.Open(null, "p/w", IdOf(b, folder, "doc.txt")));
        var psi = Assert.Single(_started);
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(psi.UseShellExecute);
            Assert.Equal(Path.Combine(Tree, "doc.txt"), Assert.Single(psi.ArgumentList)); // the path is the only argument, never a command line
        }
    }

    [Fact]
    public void OpenStartsAtMostOneActionEveryMoment()
    {
        Write("a.txt");
        Write("b.txt");
        var now = 1_000_000L;
        var b = Browser(Config(AllOn), () => now);
        var folder = TreeId(b);
        var a = IdOf(b, folder, "a.txt");
        var other = IdOf(b, folder, "b.txt");
        Assert.Null(b.Open(null, "p/w", a));
        Assert.Equal("busy", b.Open(null, "p/w", other)?.Code);
        now += FileBrowser.ActionGapMs + 1;
        Assert.Null(b.Open(null, "p/w", other));
        Assert.Equal(2, _started.Count);
    }

    // ---------------------------------------------------------------- run

    [Fact]
    public void RunStartsOnlyAProgramWithNoArguments()
    {
        if (OperatingSystem.IsWindows()) return; // there the kind of file decides, see the next test
        var tool = Write("tool.sh", "#!/bin/sh\n");
        Write("plain.txt");
        var b = Browser(Config(AllOn));
        var folder = TreeId(b);
        Assert.Equal("notrunnable", b.Execute(null, "p/w", IdOf(b, folder, "tool.sh"))?.Code); // no execute permission yet
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Assert.Null(b.Execute(null, "p/w", IdOf(b, folder, "tool.sh")));
        var psi = Assert.Single(_started);
        Assert.Equal(tool, psi.FileName);
        Assert.Empty(psi.ArgumentList);
        Assert.False(psi.UseShellExecute);
        Assert.Equal("notrunnable", b.Execute(null, "p/w", IdOf(b, folder, "plain.txt"))?.Code);
    }

    [Fact]
    public void RunNeverStartsAFolder()
    {
        Directory.CreateDirectory(Path.Combine(Tree, "sub"));
        var b = Browser(Config(AllOn));
        Assert.Equal("gone", b.Execute(null, "p/w", IdOf(b, TreeId(b), "sub"))?.Code);
        Assert.Empty(_started);
    }

    [Fact]
    public void RunOnlyWorksWhenItsOwnOptionIsOn()
    {
        if (OperatingSystem.IsWindows()) return;
        var tool = Write("tool.sh");
        File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var b = Browser(Config("\"browse\":true,\"allowPreview\":true,\"allowOpen\":true"));
        Assert.Equal("executeoff", b.Execute(null, "p/w", IdOf(b, TreeId(b), "tool.sh"))?.Code);
        Assert.Empty(_started);
    }
}
