using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace WindowShare.Tests;

sealed class TempFolder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("windowshare-test-").FullName;

    public string Place(string name, string content = "placed by the host")
    {
        var path = System.IO.Path.Combine(Path, name);
        File.WriteAllText(Exact(path), content);
        return path;
    }

    /// <summary>Every file below the folder, unfinished uploads included.</summary>
    public string[] AllFiles() => Directory.GetFiles(Path, "*", SearchOption.AllDirectories);

    public void Dispose()
    {
        // WebApplicationFactory runs its Dispose(bool) twice.
        if (!Directory.Exists(Path))
        {
            return;
        }

        foreach (var file in AllFiles())
        {
            File.SetAttributes(Exact(file), FileAttributes.Normal);
        }

        Directory.Delete(Exact(Path), recursive: true);
    }

    // Without this prefix Windows drops a trailing dot or space from the name.
    private static string Exact(string path) => $@"\\?\{path}";
}

/// <summary>The real app on a real loopback socket, sharing a temp folder of its own.</summary>
sealed class TestShare : WebApplicationFactory<Program>
{
    private readonly (string Key, string Value)[] _settings;

    static TestShare()
    {
        // The app reads its settings before a test can inspect them. If they ever stop arriving, these
        // fallbacks keep it out of Documents/WindowShare and off the network until the assert below fails.
        Environment.SetEnvironmentVariable("folder", Path.Combine(Path.GetTempPath(), "windowshare-test-fallback"));
        Environment.SetEnvironmentVariable("urls", "http://127.0.0.1:0");
    }

    public TestShare(params (string Key, string Value)[] settings)
    {
        _settings = settings;
        UseKestrel();
        Client = CreateClient();
        Assert.Equal(Folder.Path, Services.GetRequiredService<ShareStore>().RootFolder);
        Assert.True(Client.BaseAddress!.IsLoopback);
    }

    public TempFolder Folder { get; } = new();

    public HttpClient Client { get; }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("folder", Folder.Path);
        builder.UseSetting("urls", "http://127.0.0.1:0");
        builder.UseSetting("open", "false");
        builder.UseSetting("min-free-gb", "0");
        foreach (var (key, value) in _settings)
        {
            builder.UseSetting(key, value);
        }
    }

    public Task<HttpResponseMessage> PutAsync(string name, string content) =>
        Client.PutAsync($"/api/upload/{Uri.EscapeDataString(name)}", new StringContent(content));

    public Task<HttpResponseMessage> DeleteAsync(string name) =>
        Client.DeleteAsync($"/api/files/{Uri.EscapeDataString(name)}");

    public async Task<string[]> ListAsync() =>
        (await Client.GetFromJsonAsync<JsonElement>("/api/files")).EnumerateArray()
            .Select(file => file.GetProperty("name").GetString()!).ToArray();

    public Task<HttpResponseMessage> SendAsync(
        string method, string url, string? host = null, string? origin = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = content };
        request.Headers.Host = host;
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }

        return Client.SendAsync(request);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            Folder.Dispose();
        }
    }
}

static class Responses
{
    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"Expected {(int)expected}, got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    /// <summary>Checks for a JSON {error} fit to show on a phone: present, short, and without host paths.</summary>
    public static async Task ShouldFailAsync(this HttpResponseMessage response, HttpStatusCode expected)
    {
        var error = (await response.JsonAsync(expected)).GetProperty("error").GetString();
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.InRange(error.Length, 1, 200);
        Assert.DoesNotContain(@":\", error);
    }
}
