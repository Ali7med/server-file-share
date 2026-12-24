using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace WindowShare.Tests;

public sealed class HttpTests
{
    [Theory]
    [InlineData("plain.txt")]
    [InlineData("صورة العائلة.txt")]
    [InlineData("C# notes + 100% & more.txt")]
    [InlineData("a%2Fb%20c.txt")]
    [InlineData("😀.txt")]
    public async Task Put_list_and_download_round_trip(string name)
    {
        using var share = new TestShare();

        var saved = await (await share.PutAsync(name, "hello")).JsonAsync();
        var download = await share.Client.GetAsync(saved.GetProperty("url").GetString());

        Assert.Equal(name, saved.GetProperty("name").GetString());
        Assert.Equal([name], await share.ListAsync());
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("hello", await download.Content.ReadAsStringAsync());
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal(name, download.Content.Headers.ContentDisposition?.FileNameStar);
    }

    [Fact]
    public async Task Put_returns_the_name_that_was_really_used()
    {
        using var share = new TestShare();
        await share.PutAsync("a.txt", "first");

        var saved = await (await share.PutAsync("a.txt", "second")).JsonAsync();

        Assert.Equal("a (1).txt", saved.GetProperty("name").GetString());
        Assert.Equal("second", await share.Client.GetStringAsync(saved.GetProperty("url").GetString()));
    }

    [Fact]
    public async Task Multipart_saves_the_good_files_and_reports_the_refused_one()
    {
        using var share = new TestShare();
        using var form = new MultipartFormDataContent
        {
            { new StringContent("one"), "files", "one.txt" },
            { new StringContent("bad"), "files", "setup.exe" },
            { new StringContent("two"), "files", "ملف.txt" },
        };

        var result = await (await share.Client.PostAsync("/api/upload", form)).JsonAsync();

        Assert.Equal(["one.txt", "ملف.txt"], Names(result.GetProperty("saved")));
        Assert.Equal(["setup.exe"], Names(result.GetProperty("rejected")));
        Assert.Equal(["one.txt", "ملف.txt"], (await share.ListAsync()).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("--X\r\nno colon here\r\n\r\nx\r\n--X--\r\n")]
    [InlineData("--X\r\nContent-Disposition: form-data; name=\"files\"; filename=\"cut.txt\"\r\n\r\nhalf a fi")]
    public async Task A_broken_multipart_body_is_a_bad_request_that_lists_what_was_saved(string broken)
    {
        using var share = new TestShare();
        const string good = "--X\r\nContent-Disposition: form-data; name=\"files\"; filename=\"good.txt\"\r\n\r\ngood\r\n";

        await (await PostAsync(broken)).ShouldFailAsync(HttpStatusCode.BadRequest);
        await (await PostAsync(broken, new string('X', 5000))).ShouldFailAsync(HttpStatusCode.BadRequest);
        Assert.Empty(share.Folder.AllFiles());

        if (broken.StartsWith("--X"))
        {
            var result = await (await PostAsync(good + broken)).JsonAsync(HttpStatusCode.BadRequest);
            Assert.Equal(["good.txt"], Names(result.GetProperty("saved")));
            Assert.Equal([Path.Combine(share.Folder.Path, "good.txt")], share.Folder.AllFiles());
        }

        Task<HttpResponseMessage> PostAsync(string body, string boundary = "X")
        {
            var content = new StringContent(body);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
            return share.Client.PostAsync("/api/upload", content);
        }
    }

    [Fact]
    public async Task Refused_uploads_say_why_and_leave_nothing_behind()
    {
        using var share = new TestShare(("max-upload-gb", "0.000001"));
        using var full = new TestShare(("min-free-gb", "1000000000"));

        await (await share.PutAsync("setup.exe", "x")).ShouldFailAsync(HttpStatusCode.UnsupportedMediaType);
        await (await share.PutAsync("big.txt", new string('x', 5000))).ShouldFailAsync(HttpStatusCode.RequestEntityTooLarge);
        await (await full.PutAsync("a.txt", "x")).ShouldFailAsync(HttpStatusCode.InsufficientStorage);

        Assert.Empty(share.Folder.AllFiles());
        Assert.Empty(full.Folder.AllFiles());
    }

    [Fact]
    public async Task Overlong_names_upload_and_download()
    {
        using var share = new TestShare();
        var name = string.Concat(Enumerable.Repeat("صورة😀", 60)) + ".jpg";

        await (await share.PutAsync(name, "first")).JsonAsync();
        var saved = await (await share.PutAsync(name, "second")).JsonAsync();

        Assert.EndsWith(".jpg", saved.GetProperty("name").GetString());
        Assert.Equal("second", await share.Client.GetStringAsync(saved.GetProperty("url").GetString()));
    }

    [Fact]
    public async Task Range_requests_return_only_that_part()
    {
        using var share = new TestShare();
        share.Folder.Place("video.mp4", "0123456789");
        var request = new HttpRequestMessage(HttpMethod.Get, "/download/video.mp4");
        request.Headers.Range = new RangeHeaderValue(4, 6);

        var response = await share.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("456", await response.Content.ReadAsStringAsync());
        Assert.Equal("bytes 4-6/10", response.Content.Headers.ContentRange?.ToString());
    }

    public static TheoryData<string> HostPlacedNames =>
    [
        " leading space.txt",
        "tool.exe",
        ".hidden",
        "no extension",
        "50% off; [a] {b} & 'c' = #1+2, ~!@$^`.txt",
        "a..b...txt",
        "trailing dot.",
        "trailing space ",
        "cafe\u0301 \u200Fقائمة.txt",
        new string('n', 251) + ".txt", // The longest name Windows allows; saving would have shortened it.
    ];

    [Theory]
    [MemberData(nameof(HostPlacedNames))]
    public async Task Files_the_host_placed_by_hand_can_be_downloaded_and_deleted(string name)
    {
        using var share = new TestShare();
        share.Folder.Place(name);

        var files = await share.Client.GetFromJsonAsync<JsonElement>("/api/files");
        var url = Assert.Single(files.EnumerateArray()).GetProperty("url").GetString();

        Assert.Equal("placed by the host", await share.Client.GetStringAsync(url));
        Assert.Equal(HttpStatusCode.OK, (await share.DeleteAsync(name)).StatusCode);
        Assert.Empty(share.Folder.AllFiles());
    }

    [Theory]
    [InlineData("missing.txt")]
    [InlineData("a_b.txt.")] // Windows itself would open a_b.txt for this.
    [InlineData("a?b.txt")] // Must not fall through to a_b.txt, which is what saving would call it.
    [InlineData("a_b.txt::$DATA")]
    [InlineData("a_b.txt:stream")]
    [InlineData("NUL")]
    [InlineData("con")]
    [InlineData("com1.txt")]
    [InlineData("..")]
    [InlineData(".uploading")]
    public async Task Names_that_match_no_file_are_not_found(string name)
    {
        using var share = new TestShare();
        var bystander = share.Folder.Place("a_b.txt");
        // HttpClient would resolve ".." itself, so send it the way an attacker would.
        var escaped = name == ".." ? "..%5C" + Path.GetFileName(share.Folder.Path) : Uri.EscapeDataString(name);

        Assert.Equal(HttpStatusCode.NotFound, (await share.Client.GetAsync($"/download/{escaped}")).StatusCode);
        await (await share.Client.DeleteAsync($"/api/files/{escaped}")).ShouldFailAsync(HttpStatusCode.NotFound);
        Assert.True(File.Exists(bystander));
    }

    [Fact]
    public async Task Deleting_a_file_in_use_is_a_conflict_and_works_once_it_is_closed()
    {
        using var share = new TestShare();
        var path = share.Folder.Place("open.txt");

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await (await share.DeleteAsync("open.txt")).ShouldFailAsync(HttpStatusCode.Conflict);
            Assert.True(File.Exists(path));
        }

        Assert.Equal(HttpStatusCode.OK, (await share.DeleteAsync("open.txt")).StatusCode);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Deleting_a_read_only_file_is_forbidden()
    {
        using var share = new TestShare();
        var path = share.Folder.Place("locked.txt");
        File.SetAttributes(path, FileAttributes.ReadOnly);

        await (await share.DeleteAsync("locked.txt")).ShouldFailAsync(HttpStatusCode.Forbidden);

        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData("http://evil.example")]
    [InlineData("http://127.0.0.1:1")]
    [InlineData("null")]
    public async Task Writes_from_another_website_are_refused(string origin)
    {
        using var share = new TestShare();
        var path = share.Folder.Place("keep.txt");

        await (await share.SendAsync("PUT", "/api/upload/a.txt", origin: origin, content: new StringContent("x"))).ShouldFailAsync(HttpStatusCode.Forbidden);
        await (await share.SendAsync("POST", "/api/upload", origin: origin, content: Form())).ShouldFailAsync(HttpStatusCode.Forbidden);
        await (await share.SendAsync("POST", "/api/texts", origin: origin, content: JsonContent.Create(new { text = "x" }))).ShouldFailAsync(HttpStatusCode.Forbidden);
        await (await share.SendAsync("DELETE", "/api/files/keep.txt", origin: origin)).ShouldFailAsync(HttpStatusCode.Forbidden);

        Assert.Equal([path], share.Folder.AllFiles());
    }

    [Fact]
    public async Task Writes_from_the_share_itself_are_accepted()
    {
        using var share = new TestShare();
        var origin = share.Client.BaseAddress!.GetLeftPart(UriPartial.Authority);

        await (await share.SendAsync("PUT", "/api/upload/a.txt", origin: origin, content: new StringContent("x"))).JsonAsync();
        await (await share.SendAsync("POST", "/api/upload", origin: origin, content: Form())).JsonAsync();
        Assert.Equal(HttpStatusCode.OK, (await share.SendAsync("DELETE", "/api/files/a.txt", origin: origin)).StatusCode);

        Assert.Equal(["form.txt"], await share.ListAsync());
    }

    [Theory]
    [InlineData("evil.example")]
    [InlineData("evil.example:5000")]
    [InlineData("localhost.evil.example")]
    [InlineData("192.168.1.20.evil.example")]
    public async Task A_foreign_host_name_is_refused_everywhere(string host)
    {
        using var share = new TestShare();
        var path = share.Folder.Place("keep.txt");

        foreach (var url in new[] { "/", "/app.js", "/api/files", "/api/info", "/api/texts", "/api/events", "/download/keep.txt", "/nowhere" })
        {
            await (await share.SendAsync("GET", url, host)).ShouldFailAsync(HttpStatusCode.Forbidden);
        }

        // After rebinding, the hostile page's Origin and Host agree, so the Origin check alone would let these in.
        await (await share.SendAsync("DELETE", "/api/files/keep.txt", host, $"http://{host}")).ShouldFailAsync(HttpStatusCode.Forbidden);
        await (await share.SendAsync("PUT", "/api/upload/a.txt", host, $"http://{host}", new StringContent("x"))).ShouldFailAsync(HttpStatusCode.Forbidden);
        Assert.Equal([path], share.Folder.AllFiles());
    }

    [Fact]
    public async Task The_shares_own_host_names_are_accepted()
    {
        using var share = new TestShare(("allowed-hosts", "share.home, Other.Example"));
        string[] hosts =
        [
            "192.168.1.20", "192.168.1.20:5000", "[::1]", "[fe80::1]:5000",
            "localhost", "LOCALHOST:8080",
            Environment.MachineName, $"{Environment.MachineName.ToLowerInvariant()}:5000", $"{Environment.MachineName}.local",
            "share.home", "SHARE.HOME:5000", "other.example",
        ];

        foreach (var host in hosts)
        {
            foreach (var url in new[] { "/", "/api/files" })
            {
                var response = await share.SendAsync("GET", url, host);
                Assert.True(response.IsSuccessStatusCode, $"{url} with Host {host} gave {(int)response.StatusCode}");
            }
        }

        await (await share.SendAsync("GET", "/api/files", "home")).ShouldFailAsync(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_empty_host_is_accepted()
    {
        using var share = new TestShare();
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, share.Client.BaseAddress!.Port);

        // HttpClient always fills Host in, so this one is written by hand.
        await socket.GetStream().WriteAsync("GET /api/files HTTP/1.1\r\nHost:\r\nConnection: close\r\n\r\n"u8.ToArray());

        Assert.StartsWith("HTTP/1.1 200 ", await new StreamReader(socket.GetStream()).ReadToEndAsync());
    }

    [Fact]
    public async Task Too_many_writes_are_slowed_down_but_reading_still_works()
    {
        using var share = new TestShare(("rate-limit", "2"));
        await (await share.PutAsync("1.txt", "x")).JsonAsync();
        await (await share.PutAsync("2.txt", "x")).JsonAsync();

        var refused = await share.PutAsync("3.txt", "x");

        await refused.ShouldFailAsync(HttpStatusCode.TooManyRequests);
        Assert.InRange(refused.Headers.RetryAfter?.Delta?.TotalSeconds ?? 0, 1, 60);
        Assert.Equal(["1.txt", "2.txt"], (await share.ListAsync()).Order());
    }

    [Fact]
    public async Task Info_says_how_long_to_wait_without_using_up_the_limit()
    {
        using var share = new TestShare(("rate-limit", "2"));

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(0, await SecondsToWaitAsync());
        }

        await (await share.PutAsync("1.txt", "x")).JsonAsync();
        Assert.Equal(0, await SecondsToWaitAsync());
        await (await share.PutAsync("2.txt", "x")).JsonAsync();
        Assert.InRange(await SecondsToWaitAsync(), 1, 60);

        async Task<int> SecondsToWaitAsync() =>
            (await share.Client.GetFromJsonAsync<JsonElement>("/api/info")).GetProperty("retryAfterSeconds").GetInt32();
    }

    [Fact]
    public async Task Text_can_be_shared_listed_and_removed()
    {
        using var share = new TestShare();
        const string text = "https://example.com/?q=مرحبا\nline two <b>";

        var added = await (await share.Client.PostAsJsonAsync("/api/texts", new { text })).JsonAsync();
        var url = $"/api/texts/{added.GetProperty("id").GetInt32()}";
        var listed = Assert.Single((await share.Client.GetFromJsonAsync<JsonElement>("/api/texts")).EnumerateArray());

        Assert.Equal(text, listed.GetProperty("text").GetString());
        await (await share.Client.PostAsJsonAsync("/api/texts", new { text = "  " })).ShouldFailAsync(HttpStatusCode.BadRequest);
        Assert.Equal(HttpStatusCode.OK, (await share.Client.DeleteAsync(url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await share.Client.DeleteAsync(url)).StatusCode);
        Assert.Equal("[]", await share.Client.GetStringAsync("/api/texts"));
    }

    private static MultipartFormDataContent Form() => new() { { new StringContent("x"), "files", "form.txt" } };

    private static IEnumerable<string?> Names(JsonElement files) =>
        files.EnumerateArray().Select(file => file.GetProperty("name").GetString());
}
