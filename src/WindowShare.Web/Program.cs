using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using QRCoder;

const string WritePolicy = "writes";
const string DefaultBlockedExtensions = ".exe,.msi,.bat,.cmd,.com,.scr,.pif,.ps1,.vbs,.vbe,.wsf,.hta,.lnk,.reg";

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

var port = config.GetValue("port", 5000);
if (config["urls"] is null)
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

var maxUploadBytes = GigabytesToBytes(config.GetValue("max-upload-gb", 10.0));
var writesPerMinute = config.GetValue("rate-limit", 300);
var corsOrigins = SplitList(config["cors-origins"] ?? "");

builder.Services.AddSingleton(new ShareStore(
    GetShareFolder(config),
    GigabytesToBytes(config.GetValue("min-free-gb", 1.0)),
    SplitList(config["blocked-extensions"] ?? DefaultBlockedExtensions).Select(e => e.StartsWith('.') ? e : $".{e}")));
builder.Services.AddSingleton<TextBoard>();
builder.Services.AddSingleton<EventHub>();

builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxUploadBytes);

builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    if (corsOrigins.Contains("*"))
    {
        policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
    }
    else
    {
        policy.WithOrigins(corsOrigins).AllowAnyMethod().AllowAnyHeader();
    }
}));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy(WritePolicy, context => RateLimitPartition.GetFixedWindowLimiter(
        ClientAddress(context),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = writesPerMinute, Window = TimeSpan.FromMinutes(1) }));
    options.OnRejected = async (context, cancellationToken) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        }

        await context.HttpContext.Response.WriteAsJsonAsync(
            new { error = "Too many changes from this device. Wait a minute and try again." }, cancellationToken);
    };
});

var app = builder.Build();

app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (UploadRejectedException ex) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = ex.StatusCode;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (BadHttpRequestException ex) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
    {
        context.Response.StatusCode = ex.StatusCode;
        var message = ex.StatusCode == StatusCodes.Status413PayloadTooLarge
            ? "This upload is larger than the share allows."
            : ex.Message;
        await context.Response.WriteAsJsonAsync(new { error = message });
    }
});

// CORS alone only hides responses: a hostile page could still fire a form POST at this server.
app.Use(async (context, next) =>
{
    if (IsWrite(context.Request) && !IsTrustedOrigin(context.Request, corsOrigins))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { error = "Requests from other websites are not allowed." });
        return;
    }

    await next();
});

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});
app.UseRateLimiter();

app.MapGet("/api/files", (ShareStore store) => store.List());

app.MapGet("/api/info", (HttpContext context, ShareStore store) => new
{
    hostName = Environment.MachineName,
    port = context.Connection.LocalPort,
    addresses = GetLanAddresses(),
    maxUploadBytes,
    availableBytes = store.AvailableBytes(),
    blockedExtensions = store.BlockedExtensions,
});

app.MapGet("/api/qr/{address}", (string address, HttpContext context) =>
{
    if (!GetLanAddresses().Contains(address))
    {
        return Results.NotFound();
    }

    using var generator = new QRCodeGenerator();
    using var data = generator.CreateQrCode($"http://{address}:{context.Connection.LocalPort}", QRCodeGenerator.ECCLevel.M);
    return Results.Bytes(new PngByteQRCode(data).GetGraphic(8), "image/png");
});

app.MapGet("/api/events", (HttpContext context, EventHub events, IHostApplicationLifetime lifetime) =>
{
    var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
    context.Response.RegisterForDispose(stop);
    return TypedResults.ServerSentEvents(events.Subscribe(stop.Token));
});

app.MapGet("/download/{fileName}", (string fileName, ShareStore store) =>
    store.ResolveForDownload(fileName) is { } path
        ? Results.File(path, "application/octet-stream", Path.GetFileName(path))
        : Results.NotFound());

var writes = app.MapGroup("").RequireRateLimiting(WritePolicy);

// Raw-body upload for scripts/other programs: PUT the file bytes directly, no multipart needed.
// e.g. curl -T myfile.zip http://<host>:<port>/api/upload/myfile.zip
writes.MapPut("/api/upload/{fileName}", async (string fileName, HttpContext context, ShareStore store, EventHub events) =>
{
    store.EnsureSpaceFor(context.Request.ContentLength ?? 0);
    var saved = await store.SaveAsync(fileName, context.Request.Body, context.RequestAborted);
    events.Publish(EventFrom(context, "file-added", saved.Name));
    return Results.Ok(new { name = saved.Name, url = saved.Url });
});

writes.MapPost("/api/upload", async (HttpContext context, ShareStore store, EventHub events) =>
{
    if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType) ||
        !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
        HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 } boundary)
    {
        return Results.BadRequest(new { error = "Expected multipart/form-data." });
    }

    store.EnsureSpaceFor(context.Request.ContentLength ?? 0);

    var saved = new List<object>();
    var rejected = new List<object>();
    var failureStatus = StatusCodes.Status400BadRequest;

    // Read section by section: ReadFormAsync would first buffer whole files in the temp folder.
    var reader = new MultipartReader(boundary, context.Request.Body);
    while (await reader.ReadNextSectionAsync(context.RequestAborted) is { } section)
    {
        if (section.GetContentDispositionHeader() is not { } disposition || !disposition.IsFileDisposition())
        {
            continue;
        }

        var name = HeaderUtilities.RemoveQuotes(
            disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
        if (string.IsNullOrEmpty(name))
        {
            continue;
        }

        try
        {
            var file = await store.SaveAsync(name, section.Body, context.RequestAborted);
            saved.Add(new { name = file.Name, url = file.Url });
            events.Publish(EventFrom(context, "file-added", file.Name));
        }
        catch (UploadRejectedException ex)
        {
            rejected.Add(new { name, error = ex.Message });
            failureStatus = ex.StatusCode;
        }
    }

    if (saved.Count > 0)
    {
        return Results.Ok(new { saved, rejected });
    }

    var error = rejected.Count > 0 ? "None of the files could be saved." : "No files were included in the request.";
    return Results.Json(new { error, saved, rejected }, statusCode: failureStatus);
});

writes.MapDelete("/api/files/{fileName}", (string fileName, HttpContext context, ShareStore store, EventHub events) =>
{
    if (!store.Delete(fileName))
    {
        return Results.NotFound();
    }

    events.Publish(EventFrom(context, "file-removed", fileName));
    return Results.Ok();
});

app.MapGet("/api/texts", (TextBoard texts) => texts.List());

writes.MapPost("/api/texts", (TextRequest request, HttpContext context, TextBoard texts, EventHub events) =>
{
    if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > TextBoard.MaxLength)
    {
        return Results.BadRequest(new { error = $"Text must be between 1 and {TextBoard.MaxLength:N0} characters." });
    }

    var entry = texts.Add(request.Text, DeviceName(context));
    events.Publish(EventFrom(context, "text-added"));
    return Results.Ok(entry);
}).WithMetadata(new RequestSizeLimitAttribute(1_000_000));

writes.MapDelete("/api/texts/{id:int}", (int id, HttpContext context, TextBoard texts, EventHub events) =>
{
    if (!texts.Remove(id))
    {
        return Results.NotFound();
    }

    events.Publish(EventFrom(context, "text-removed"));
    return Results.Ok();
});

app.Lifetime.ApplicationStarted.Register(() =>
    PrintStartupBanner(app.Urls, app.Services.GetRequiredService<ShareStore>()));

app.Run();

static long GigabytesToBytes(double gigabytes) => (long)(gigabytes * 1024 * 1024 * 1024);

static string[] SplitList(string value) =>
    value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

static string GetShareFolder(IConfiguration configuration)
{
    var folder = configuration["folder"] ?? configuration["ShareFolder"] ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "WindowShare");

    Directory.CreateDirectory(folder);
    return folder;
}

static bool IsWrite(HttpRequest request) =>
    !HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method) && !HttpMethods.IsOptions(request.Method);

// Browsers always send Origin on cross-site writes; curl, scripts and other programs send none.
static bool IsTrustedOrigin(HttpRequest request, string[] allowedOrigins)
{
    var origin = request.Headers.Origin.ToString();
    return origin.Length == 0
        || allowedOrigins.Contains("*")
        || allowedOrigins.Contains(origin, StringComparer.OrdinalIgnoreCase)
        || (Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            uri.Authority.Equals(request.Host.Value, StringComparison.OrdinalIgnoreCase));
}

static string ClientAddress(HttpContext context)
{
    var address = context.Connection.RemoteIpAddress;
    return (address is { IsIPv4MappedToIPv6: true } ? address.MapToIPv4() : address)?.ToString() ?? "unknown";
}

static string DeviceName(HttpContext context)
{
    var remote = context.Connection.RemoteIpAddress;
    var isThisMachine = remote is not null &&
        (IPAddress.IsLoopback(remote) || remote.Equals(context.Connection.LocalIpAddress));
    return isThisMachine ? Environment.MachineName : ClientAddress(context);
}

static ShareEvent EventFrom(HttpContext context, string kind, string? name = null) =>
    new(kind, name, DeviceName(context), context.Request.Headers["X-Client-Id"].FirstOrDefault());

static void PrintStartupBanner(ICollection<string> urls, ShareStore store)
{
    var port = new Uri(urls.First().Replace("*", "localhost").Replace("+", "localhost")).Port;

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

// Adapters with a gateway come first: virtual ones (WSL, Hyper-V) have none and phones can't reach them.
static List<string> GetLanAddresses() =>
    NetworkInterface.GetAllNetworkInterfaces()
        .Where(nic => nic.OperationalStatus == OperationalStatus.Up &&
                      nic.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .Select(nic => nic.GetIPProperties())
        .OrderByDescending(ip => ip.GatewayAddresses.Any(gateway => !gateway.Address.Equals(IPAddress.Any)))
        .SelectMany(ip => ip.UnicastAddresses)
        .Select(unicast => unicast.Address)
        .Where(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
        .Select(address => address.ToString())
        .ToList();
