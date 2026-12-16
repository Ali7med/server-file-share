using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

var builder = WebApplication.CreateBuilder(args);

var port = GetPort(args, builder.Configuration);
if (!args.Any(a => a.StartsWith("--urls", StringComparison.OrdinalIgnoreCase)) &&
    Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is null)
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

builder.Services.AddSingleton(new ShareStore(GetShareFolder(args, builder.Configuration)));
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = long.MaxValue;
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = null);
builder.Services.AddCors(options =>
    options.AddDefaultPolicy(policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

var app = builder.Build();

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

app.MapGet("/api/files", (ShareStore store) => Results.Ok(store.List()));

app.MapGet("/api/info", (ShareStore store) => Results.Ok(new
{
    hostName = Environment.MachineName,
    port,
    addresses = GetLanAddresses().ToList(),
}));

// Raw-body upload for scripts/other programs: PUT the file bytes directly, no multipart needed.
// e.g. curl -T myfile.zip http://<host>:<port>/api/upload/myfile.zip
app.MapPut("/api/upload/{fileName}", async (string fileName, HttpRequest request, ShareStore store) =>
{
    var saved = await store.SaveAsync(fileName, request.Body);
    return Results.Ok(new { name = saved, url = $"/download/{Uri.EscapeDataString(saved)}" });
});

app.MapGet("/download/{fileName}", (string fileName, ShareStore store) =>
{
    var path = store.ResolveForDownload(fileName);
    if (path is null)
    {
        return Results.NotFound();
    }

    return Results.File(path, "application/octet-stream", Path.GetFileName(path));
});

app.MapPost("/api/upload", async (HttpRequest request, ShareStore store) =>
{
    if (!request.HasFormContentType)
    {
        return Results.BadRequest("Expected multipart/form-data.");
    }

    var form = await request.ReadFormAsync();
    var saved = new List<string>();

    foreach (var file in form.Files)
    {
        if (file.Length == 0)
        {
            continue;
        }

        await using var stream = file.OpenReadStream();
        var savedName = await store.SaveAsync(file.FileName, stream);
        saved.Add(savedName);
    }

    return Results.Ok(new
    {
        saved = saved.Select(name => new { name, url = $"/download/{Uri.EscapeDataString(name)}" })
    });
});

app.MapDelete("/api/files/{fileName}", (string fileName, ShareStore store) =>
    store.Delete(fileName) ? Results.Ok() : Results.NotFound());

PrintStartupBanner(port, app.Services.GetRequiredService<ShareStore>());

app.Run();

static int GetPort(string[] args, IConfiguration configuration)
{
    var fromArgs = args.SkipWhile(a => a != "--port").Skip(1).FirstOrDefault();
    if (fromArgs is not null && int.TryParse(fromArgs, out var parsed))
    {
        return parsed;
    }

    return configuration.GetValue<int?>("Port") ?? 5000;
}

static string GetShareFolder(string[] args, IConfiguration configuration)
{
    var fromArgs = args.SkipWhile(a => a != "--folder").Skip(1).FirstOrDefault();
    var folder = fromArgs ?? configuration["ShareFolder"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WindowShare");

    Directory.CreateDirectory(folder);
    return folder;
}

static void PrintStartupBanner(int port, ShareStore store)
{
    Console.WriteLine();
    Console.WriteLine("WindowShare is running.");
    Console.WriteLine($"Shared folder: {store.RootFolder}");
    Console.WriteLine();
    Console.WriteLine("Open one of these addresses on any device on this network:");
    Console.WriteLine($"  http://localhost:{port}   (this PC only)");

    foreach (var address in GetLanAddresses())
    {
        Console.WriteLine($"  http://{address}:{port}");
    }

    Console.WriteLine();
}

static IEnumerable<string> GetLanAddresses()
{
    foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
    {
        if (nic.OperationalStatus != OperationalStatus.Up ||
            nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
        {
            continue;
        }

        foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
        {
            if (unicast.Address.AddressFamily == AddressFamily.InterNetwork &&
                !IPAddress.IsLoopback(unicast.Address))
            {
                yield return unicast.Address.ToString();
            }
        }
    }
}

sealed class ShareStore(string rootFolder)
{
    public string RootFolder { get; } = rootFolder;

    public IReadOnlyList<FileEntry> List() =>
        Directory.EnumerateFiles(RootFolder)
            .Select(path => new FileInfo(path))
            .OrderByDescending(info => info.LastWriteTimeUtc)
            .Select(info => new FileEntry(info.Name, info.Length, info.LastWriteTimeUtc, $"/download/{Uri.EscapeDataString(info.Name)}"))
            .ToList();

    public async Task<string> SaveAsync(string requestedName, Stream content)
    {
        var safeName = SafeName(requestedName);
        var destination = UniquePath(safeName);

        await using var fileStream = File.Create(destination);
        await content.CopyToAsync(fileStream);

        return Path.GetFileName(destination);
    }

    public string? ResolveForDownload(string fileName)
    {
        var path = Path.Combine(RootFolder, SafeName(fileName));
        return File.Exists(path) ? path : null;
    }

    public bool Delete(string fileName)
    {
        var path = Path.Combine(RootFolder, SafeName(fileName));
        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    private static string SafeName(string fileName)
    {
        var name = Path.GetFileName(fileName);
        return string.IsNullOrWhiteSpace(name) ? Guid.NewGuid().ToString("N") : name;
    }

    private string UniquePath(string fileName)
    {
        var path = Path.Combine(RootFolder, fileName);
        if (!File.Exists(path))
        {
            return path;
        }

        var baseName = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 1; ; i++)
        {
            var candidate = Path.Combine(RootFolder, $"{baseName} ({i}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }
}

sealed record FileEntry(string Name, long Size, DateTime ModifiedUtc, string Url);
