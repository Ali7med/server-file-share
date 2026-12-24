using System.Text;

namespace WindowShare.Tests;

public sealed class ShareStoreTests : IDisposable
{
    private readonly TempFolder _folder = new();
    private readonly ShareStore _store;

    public ShareStoreTests() => _store = new ShareStore(_folder.Path, minFreeBytes: 0, [".exe", ".bat"]);

    public void Dispose() => _folder.Dispose();

    [Theory]
    [InlineData(@"..\..\escape.txt")]
    [InlineData("../../escape.txt")]
    [InlineData(@"C:\Windows\escape.txt")]
    [InlineData("C:escape.txt")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    public async Task Any_name_is_saved_directly_inside_the_share(string name)
    {
        var saved = await SaveAsync(name, "x");

        Assert.Equal([Path.Combine(_folder.Path, saved)], _folder.AllFiles());
    }

    [Fact]
    public async Task Traversal_cannot_read_or_delete_outside_the_share()
    {
        using var outside = new TempFolder();
        var secret = outside.Place("secret.txt");
        var relative = Path.GetRelativePath(_folder.Path, secret);

        foreach (var name in new[] { relative, relative.Replace('\\', '/'), secret })
        {
            Assert.Null(_store.ResolveForDownload(name));
            Assert.False(_store.Delete(name));
        }

        Assert.True(File.Exists(secret));
    }

    [Fact]
    public async Task Same_name_twice_keeps_both_and_leaves_the_first_unchanged()
    {
        var first = await SaveAsync("photo.jpg", "first");
        var second = await SaveAsync("photo.jpg", "second");

        Assert.Equal("photo.jpg", first);
        Assert.Equal("photo (1).jpg", second);
        Assert.Equal("first", Read(first));
        Assert.Equal("second", Read(second));
    }

    [Fact]
    public async Task Parallel_saves_of_one_name_all_survive_with_their_own_content()
    {
        var contents = Enumerable.Range(0, 40).Select(i => $"upload {i}").ToArray();

        var names = await Task.WhenAll(contents.Select(content => Task.Run(() => SaveAsync("photo.jpg", content))));

        Assert.Equal(contents, names.Select(Read));
        Assert.Equal(contents.Length, _folder.AllFiles().Length);
    }

    [Fact]
    public async Task An_upload_that_breaks_midway_leaves_nothing_behind()
    {
        await Assert.ThrowsAsync<IOException>(() =>
            _store.SaveAsync("video.mp4", new BreakingStream(bytesBeforeFailure: 300_000), CancellationToken.None));

        Assert.Empty(_store.List());
        Assert.Empty(_folder.AllFiles());
    }

    [Theory]
    [InlineData("what: is? this*.txt")]
    [InlineData("a<b>|\"c\".txt")]
    [InlineData("notes.txt...")]
    [InlineData("notes.txt . ")]
    [InlineData("CON")]
    [InlineData("nul.txt")]
    [InlineData("com1.tar.gz")]
    [InlineData("AUX .txt")]
    [InlineData("COM¹")]
    [InlineData("CONOUT$")]
    [InlineData("NUL{300 spaces}x")] // Shortening cuts these down to a reserved name.
    [InlineData("COM1{300 spaces}x.txt")]
    public async Task Names_windows_cannot_hold_are_saved_as_ordinary_files(string name)
    {
        name = name.Replace("{300 spaces}", new string(' ', 300));
        var saved = await SaveAsync(name, "content");

        Assert.Equal([saved], _store.List().Select(file => file.Name));
        Assert.Equal("content", Read(saved));
        Assert.Equal(-1, saved.IndexOfAny(Path.GetInvalidFileNameChars()));
        Assert.False(saved.EndsWith('.') || saved.EndsWith(' '));
        Assert.NotNull(_store.ResolveForDownload(saved));
        Assert.True(_store.Delete(saved));
    }

    [Theory]
    [InlineData("setup.exe")]
    [InlineData("SETUP.EXE")]
    [InlineData("setup.exe.")]
    [InlineData("setup.exe . .")]
    [InlineData("photo.jpg.bat")]
    public async Task Blocked_extensions_are_refused(string name)
    {
        var ex = await Assert.ThrowsAsync<UploadRejectedException>(() => SaveAsync(name, "x"));

        Assert.Equal(415, ex.StatusCode);
        Assert.Empty(_folder.AllFiles());
    }

    [Theory]
    [InlineData("")]
    [InlineData("a")] // Shifts the emoji by one, so one of the two cases would cut a pair in half.
    public async Task Overlong_names_are_shortened_without_breaking_emoji_or_the_extension(string prefix)
    {
        var name = prefix + string.Concat(Enumerable.Repeat("😀", 300)) + ".txt";
        var contents = Enumerable.Range(0, 12).Select(i => $"copy {i}").ToArray();

        var saved = new List<string>();
        foreach (var content in contents)
        {
            saved.Add(await SaveAsync(name, content));
        }

        Assert.Equal(contents, saved.Select(Read));
        Assert.All(saved, shortened =>
        {
            Assert.StartsWith(prefix + "😀😀", shortened);
            Assert.EndsWith(".txt", shortened);
            Assert.InRange(shortened.Length, 1, 255);
            Assert.DoesNotContain(shortened.EnumerateRunes(), rune => rune == Rune.ReplacementChar);
        });
    }

    [Fact]
    public async Task Shortening_never_produces_a_blocked_extension()
    {
        await Assert.ThrowsAsync<UploadRejectedException>(() => SaveAsync(new string('a', 300) + ".exe", "x"));

        for (var length = 0; length <= 260; length++)
        {
            foreach (var tail in new[] { new string('b', 300), "." + new string('b', 300), new string(' ', 300) + "b" })
            {
                try
                {
                    var saved = await SaveAsync(new string('a', length) + ".exe" + tail, "x");
                    Assert.False(saved.TrimEnd('.', ' ').EndsWith(".exe", StringComparison.OrdinalIgnoreCase), saved);
                }
                catch (UploadRejectedException)
                {
                    // Refusing is safe too.
                }
            }
        }
    }

    [Fact]
    public async Task An_upload_is_refused_when_the_disk_is_too_full()
    {
        var store = new ShareStore(_folder.Path, minFreeBytes: long.MaxValue, []);

        // Uploads without a Content-Length only meet the check inside SaveAsync.
        var ex = await Assert.ThrowsAsync<UploadRejectedException>(() =>
            store.SaveAsync("a.txt", new MemoryStream([1]), CancellationToken.None));

        Assert.Equal(507, ex.StatusCode);
        Assert.Throws<UploadRejectedException>(() => store.EnsureSpaceFor(1));
        Assert.Empty(_folder.AllFiles());
    }

    private async Task<string> SaveAsync(string name, string content) =>
        (await _store.SaveAsync(name, new MemoryStream(Encoding.UTF8.GetBytes(content)), CancellationToken.None)).Name;

    private string Read(string name) => File.ReadAllText(Path.Combine(_folder.Path, name));

    private sealed class BreakingStream(int bytesBeforeFailure) : MemoryStream(new byte[bytesBeforeFailure])
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            await base.ReadAsync(buffer, cancellationToken) is > 0 and var read
                ? read
                : throw new IOException("The phone left the network.");
    }
}
