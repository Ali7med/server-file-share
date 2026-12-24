using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using QRCoder;

const string DefaultBlockedExtensions = ".exe,.msi,.bat,.cmd,.com,.scr,.pif,.ps1,.vbs,.vbe,.wsf,.hta,.lnk,.reg";

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    // The command-line parser has no bare flags: a lone --open would swallow the argument after it.
    Args = [.. args.Select(arg => arg.Equals("--open", StringComparison.OrdinalIgnoreCase) ? "--open=true" : arg)],
    // A published copy has wwwroot beside the exe, whatever the current directory is. "dotnet run" has not.
    ContentRootPath = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null,
});
var config = builder.Configuration;

var port = Setting("port", 5000, value => value is >= 0 and <= IPEndPoint.MaxPort);
if (config["urls"] is { Length: > 0 } urls)
{
    port = BindingAddress.Parse(urls.Split(';')[0]).Port;
}
else
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

var maxUploadBytes = GigabytesToBytes(Setting("max-upload-gb", 10.0, value => value > 0));
var writesPerMinute = Setting("rate-limit", 300, value => value > 0);
var openBrowser = Setting("open", false);
var corsOrigins = SplitList(config["cors-origins"] ?? "");

// MachineName is cut to 15 characters on Windows; the DNS host name is the full one.
string[] machineNames = [Environment.MachineName, Dns.GetHostName()];
string[] allowedHosts =
[
    "localhost",
    .. machineNames,
    .. machineNames.Select(name => $"{name}.local"),
    .. SplitList(config["allowed-hosts"] ?? "").Select(host => new HostString(host).Host),
];

builder.Services.AddSingleton(new ShareStore(
    GetShareFolder(config),
    GigabytesToBytes(Setting("min-free-gb", 1.0, value => value >= 0)),
    SplitList(config["blocked-extensions"] ?? DefaultBlockedExtensions).Select(e => e.StartsWith('.') ? e : $".{e}")));
builder.Services.AddSingleton<TextBoard>();
builder.Services.AddSingleton<EventHub>();

// Both log a failed start with a full stack trace; the exception still reaches app.Run() below.
builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", LogLevel.None);
builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", level => level is LogLevel.Warning or LogLevel.Error);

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

// Keyed by address and not by request, so that /api/info can look up the write limit during a read.
var limiter = PartitionedRateLimiter.Create<(string Address, bool IsWrite), string>(client => client.IsWrite
    ? RateLimitPartition.GetFixedWindowLimiter(
        client.Address,
        _ => new FixedWindowRateLimiterOptions { PermitLimit = writesPerMinute, Window = TimeSpan.FromMinutes(1) })
    : RateLimitPartition.GetNoLimiter("reads"));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = limiter.WithTranslatedKey<HttpContext>(
        context => (ClientAddress(context), IsWrite(context.Request)), leaveOpen: false);
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.Headers.RetryAfter =
            SecondsToWait(context.Lease).ToString(CultureInfo.InvariantCulture);

        await context.HttpContext.Response.WriteAsJsonAsync(
            new { error = "Too many changes from this device. Wait a minute and try again." }, cancellationToken);
    };
});

var app = builder.Build();

// DNS rebinding: a hostile site can point its own domain at this PC and become "same origin" with the share.
app.Use(async (context, next) =>
{
    if (!IsTrustedHost(context.Request.Host, allowedHosts))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new
        {
            error = "This address is not allowed. Use the PC's IP address, or start WindowShare with --allowed-hosts and this name.",
        });
        return;
    }

    await next();
});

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

app.MapGet("/api/info", (HttpContext context, ShareStore store) =>
{
    // Asking for zero permits only looks: it fails when none are left and never uses one up.
    using var nextWrite = limiter.AttemptAcquire((ClientAddress(context), IsWrite: true), permitCount: 0);
    return new
    {
        hostName = Environment.MachineName,
        port = context.Connection.LocalPort,
        addresses = GetLanAddresses(),
        maxUploadBytes,
        availableBytes = store.AvailableBytes(),
        blockedExtensions = store.BlockedExtensions,
        retryAfterSeconds = nextWrite.IsAcquired ? 0 : SecondsToWait(nextWrite),
    };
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
        ? Results.File(path, "application/octet-stream", Path.GetFileName(path), enableRangeProcessing: true)
        : Results.NotFound());

// Raw-body upload for scripts/other programs: PUT the file bytes directly, no multipart needed.
// e.g. curl -T myfile.zip http://<host>:<port>/api/upload/myfile.zip
app.MapPut("/api/upload/{fileName}", async (string fileName, HttpContext context, ShareStore store, EventHub events) =>
{
    store.EnsureSpaceFor(context.Request.ContentLength ?? 0);
    var saved = await store.SaveAsync(fileName, context.Request.Body, context.RequestAborted);
    events.Publish(EventFrom(context, "file-added", saved.Name));
    return Results.Ok(new { name = saved.Name, url = saved.Url });
});

app.MapPost("/api/upload", async (HttpContext context, ShareStore store, EventHub events) =>
{
    if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var contentType) ||
        !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) ||
        HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 and <= 128 } boundary)
    {
        return Results.BadRequest(new { error = "Expected multipart/form-data." });
    }

    store.EnsureSpaceFor(context.Request.ContentLength ?? 0);

    var saved = new List<object>();
    var rejected = new List<object>();
    var failureStatus = StatusCodes.Status400BadRequest;

    // Read section by section: ReadFormAsync would first buffer whole files in the temp folder.
    var reader = new MultipartReader(boundary, context.Request.Body);
    try
    {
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
    }
    catch (Exception ex) when (IsBrokenMultipart(ex))
    {
        return Results.BadRequest(new { error = "The upload was cut short or is not valid multipart/form-data.", saved, rejected });
    }

    if (saved.Count > 0)
    {
        return Results.Ok(new { saved, rejected });
    }

    var error = rejected.Count > 0 ? "None of the files could be saved." : "No files were included in the request.";
    return Results.Json(new { error, saved, rejected }, statusCode: failureStatus);
});

app.MapDelete("/api/files/{fileName}", (string fileName, HttpContext context, ShareStore store, EventHub events) =>
{
    try
    {
        if (!store.Delete(fileName))
        {
            return Results.Json(
                new { error = "This file is no longer in the share. Refresh the list." },
                statusCode: StatusCodes.Status404NotFound);
        }
    }
    catch (UnauthorizedAccessException)
    {
        return Results.Json(
            new { error = "This file is protected and can't be deleted from here. Delete it on the PC instead." },
            statusCode: StatusCodes.Status403Forbidden);
    }
    catch (IOException)
    {
        return Results.Json(
            new { error = "This file is in use right now. Wait for downloads to finish or close it on the PC, then try again." },
            statusCode: StatusCodes.Status409Conflict);
    }

    events.Publish(EventFrom(context, "file-removed", fileName));
    return Results.Ok();
});

app.MapGet("/api/texts", (TextBoard texts) => texts.List());

app.MapPost("/api/texts", (TextRequest request, HttpContext context, TextBoard texts, EventHub events) =>
{
    if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > TextBoard.MaxLength)
    {
        return Results.BadRequest(new { error = $"Text must be between 1 and {TextBoard.MaxLength:N0} characters." });
    }

    var entry = texts.Add(request.Text, DeviceName(context));
    events.Publish(EventFrom(context, "text-added"));
    return Results.Ok(entry);
}).WithMetadata(new RequestSizeLimitAttribute(1_000_000));

app.MapDelete("/api/texts/{id:int}", (int id, HttpContext context, TextBoard texts, EventHub events) =>
{
    if (!texts.Remove(id))
    {
        return Results.NotFound();
    }

    events.Publish(EventFrom(context, "text-removed"));
    return Results.Ok();
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    // Read back from the server because port 0 means "pick one". An in-memory test server has no address at all.
    var addresses = ((IApplicationBuilder)app).ServerFeatures.Get<IServerAddressesFeature>()?.Addresses;
    if (addresses?.FirstOrDefault() is not { } address)
    {
        return;
    }

    var listeningPort = BindingAddress.Parse(address).Port;
    PrintStartupBanner(listeningPort, app.Services.GetRequiredService<ShareStore>());
    if (openBrowser)
    {
        OpenBrowser($"http://localhost:{listeningPort}");
    }
});

try
{
    app.Run();
}
catch (Exception ex) when (ex.InnerException is AddressInUseException
    || ex is SocketException { SocketErrorCode: SocketError.AccessDenied })
{
    // Windows answers "access denied" for ports it has reserved, for example for Hyper-V.
    Console.Error.WriteLine($"Port {port} is already in use, maybe by another WindowShare window, or reserved by Windows. Close the other program or choose another port, for example: --port {(port == 8080 ? 5000 : 8080)}");
    Environment.ExitCode = 1;
}

// A mistyped flag should read as one plain line, not a stack trace.
T Setting<T>(string key, T fallback, Predicate<T>? isValid = null)
{
    try
    {
        var value = config.GetValue(key, fallback)!;
        if (isValid is null || isValid(value))
        {
            return value;
        }
    }
    catch (InvalidOperationException)
    {
        // Not even the right type.
    }

    Console.Error.WriteLine($"\"{config[key]}\" is not a valid value for --{key}. Example: --{key}={fallback}");
    Environment.Exit(1);
    throw new UnreachableException();
}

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

// Only a name can be rebound, so an IP address is always fine. Browsers never send an empty Host.
static bool IsTrustedHost(HostString host, string[] allowedHosts) =>
    !host.HasValue
    || IPAddress.TryParse(host.Host, out _)
    || allowedHosts.Contains(host.Host, StringComparer.OrdinalIgnoreCase);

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

// The reader reports a missing end as a plain IOException. Only its text tells it from a failing disk.
static bool IsBrokenMultipart(Exception ex) =>
    ex is InvalidDataException || (ex is IOException && ex.Message.StartsWith("Unexpected end of Stream", StringComparison.Ordinal));

static int SecondsToWait(RateLimitLease lease) =>
    lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)) : 60;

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

static void OpenBrowser(string url)
{
    try
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Could not open the browser ({ex.Message}). Open {url} yourself.");
    }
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
