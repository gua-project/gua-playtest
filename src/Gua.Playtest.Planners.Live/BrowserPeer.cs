using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gua.Playtest.Planners.Live;

internal sealed record MediaSample(long Frames, long Bytes, string Jpeg);

/// <summary>One private Chromium profile and one loopback connection. The peer can
/// negotiate media but has neither an API key nor an event path to the Planner.</summary>
internal sealed class BrowserPeer
{
    private readonly TaskCompletionSource<WebSocket> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource disconnected = new();
    private readonly object releaseGate = new();
    private Task<bool>? releaseTask;
    private readonly string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private Process? process;
    private DirectoryInfo? profile;
    private WebApplication? app;
    private WebSocket? socket;
    private Task<byte[]>? next;
    private int accepted;
    public CancellationToken Disconnected => disconnected.Token;
    internal DirectoryInfo Profile => profile ??= Directory.CreateTempSubdirectory("gua-live-");
    internal static string? BrowserPath => OperatingSystem.IsWindows() ? new[]
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe")
    }.FirstOrDefault(path => Path.IsPathFullyQualified(path) && File.Exists(path)) : null;

    public async Task<string> OfferAsync(CancellationToken token)
    {
        var browser = BrowserPath ?? throw new PlatformNotSupportedException();
        var builder = WebApplication.CreateEmptyBuilder(new() { Args = [] });
        builder.Logging.ClearProviders();
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(1));
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.Protocols = HttpProtocols.Http1);
            options.Limits.MaxConcurrentConnections = 8;
            options.Limits.MaxConcurrentUpgradedConnections = 1;
            options.Limits.MaxRequestBodySize = 0;
            options.Limits.MaxRequestHeadersTotalSize = 8192;
        });
        app = builder.Build();
        app.UseWebSockets();
        app.Run(ServeAsync);
        await app.StartAsync(token);
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(browser)
        {
            WorkingDirectory = Path.GetDirectoryName(browser)!,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "SystemDrive", "WINDIR", "TEMP", "TMP", "LOCALAPPDATA", "USERPROFILE" })
            if (Environment.GetEnvironmentVariable(name) is { } value) start.Environment[name] = value;
        foreach (var arg in new[] { "--headless=new", "--no-first-run", "--no-default-browser-check", "--disable-sync",
            "--disable-extensions", "--disable-background-networking", "--disable-breakpad", "--mute-audio",
            "--autoplay-policy=no-user-gesture-required", "--user-data-dir=" + Profile.FullName, app.Urls.Single() + "/#" + nonce })
            start.ArgumentList.Add(arg);
        token.ThrowIfCancellationRequested();
        process = Process.Start(start) ?? throw new IOException();
        process.StandardInput.Close();
        process.Exited += (_, _) => disconnected.Cancel();
        process.EnableRaisingEvents = true;
        Drain(process.StandardOutput);
        Drain(process.StandardError);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, Disconnected);
        socket = await connected.Task.WaitAsync(lifetime.Token);
        next = ReadAsync(65536);
        var offer = Encoding.UTF8.GetString(await NextAsync(64, lifetime.Token));
        if (!offer.StartsWith("v=0", StringComparison.Ordinal) || !offer.Contains("m=audio ") ||
            !offer.Contains("m=video ") || !offer.Contains("H264/90000", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        return offer;
    }

    // Keep a receive active during inference and dispatch too. A media peer
    // disconnect must revoke the pending proposal before the next ShowAsync.
    private async Task<byte[]> ReadAsync(int limit)
    {
        try { return await SocketMessage.ReadAsync(socket!, limit, Disconnected); }
        catch (Exception) { await disconnected.CancelAsync(); return []; }
    }

    private async Task<byte[]> NextAsync(int nextLimit, CancellationToken token)
    {
        var message = await next!.WaitAsync(token);
        if (message.Length == 0) throw new IOException();
        next = ReadAsync(nextLimit);
        return message;
    }

    private static void Drain(StreamReader source) =>
        _ = source.BaseStream.CopyToAsync(Stream.Null).ContinueWith(t => _ = t.Exception,
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);

    private async Task ServeAsync(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var authority = "127.0.0.1:" + context.Connection.LocalPort;
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["Permissions-Policy"] = "camera=(), microphone=(), display-capture=()";
        response.Headers.ContentSecurityPolicy = $"default-src 'none'; script-src 'unsafe-inline'; connect-src ws://{authority}; frame-ancestors 'none'; base-uri 'none'";
        if (request.Method != "GET" || request.Host.Value != authority || request.QueryString.HasValue ||
            request.Headers["Sec-Fetch-Site"] == "cross-site")
        { response.StatusCode = 403; return; }
        if (request.Path == "/")
        {
            response.ContentType = "text/html; charset=utf-8";
            using var page = typeof(BrowserPeer).Assembly.GetManifestResourceStream("Gua.Playtest.Planners.Live.peer.html")!;
            await page.CopyToAsync(response.Body, context.RequestAborted);
            return;
        }
        if (request.Path != "/peer" || request.Headers.Origin.ToString() != "http://" + authority ||
            !context.WebSockets.IsWebSocketRequest || request.Headers.SecWebSocketProtocol.ToString() != nonce ||
            Interlocked.Exchange(ref accepted, 1) != 0)
        { response.StatusCode = 403; return; }
        try
        {
            using var instance = await context.WebSockets.AcceptWebSocketAsync(nonce);
            connected.TrySetResult(instance);
            await finished.Task.WaitAsync(context.RequestAborted);
        }
        finally { disconnected.Cancel(); }
    }

    public async Task AnswerAsync(string answer, CancellationToken token)
    {
        await SendTextAsync(answer, token);
        if (!Encoding.UTF8.GetString(await NextAsync(1024 * 1024, token)).Equals("started", StringComparison.Ordinal))
            throw new InvalidDataException();
    }

    public async Task<MediaSample> ShowAsync(byte[] image, CancellationToken token)
    {
        await socket!.SendAsync(image.AsMemory(), WebSocketMessageType.Binary, true, token);
        var message = await NextAsync(1024 * 1024, token);
        var sample = JsonSerializer.Deserialize<MediaSample>(message, JsonSerializerOptions.Web);
        if (sample is not { Frames: > 0, Bytes: > 0 } ||
            !sample.Jpeg.StartsWith("data:image/jpeg;base64,/9j/", StringComparison.Ordinal)) throw new InvalidDataException();
        return sample;
    }

    private ValueTask SendTextAsync(string text, CancellationToken token) =>
        socket!.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, token);

    internal ValueTask StopVideoAsync(CancellationToken token) => SendTextAsync("stop", token);

    public Task<bool> ReleaseAsync()
    {
        lock (releaseGate) return releaseTask ??= ReleaseCoreAsync();
    }

    private async Task<bool> ReleaseCoreAsync()
    {
        finished.TrySetResult();
        // Closing the HTTP host must not consume the profile cleanup window.
        var server = ReleaseServerAsync();
        bool released = true;
        try
        {
            if (process is not null)
            {
                // Own only the launched handle. Neither a matching name nor
                // process ancestry authorizes terminating another process.
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(1));
            }
        }
        catch (Exception) { released = false; }
        finally { process?.Dispose(); }
        if (profile is not null)
        {
            // Wait for Windows to release inherited locks without extending the
            // Runner's own cleanup deadline or claiming a retained profile is gone.
            long start = Stopwatch.GetTimestamp();
            while (true)
            {
                try { profile.Delete(recursive: true); break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromMilliseconds(1500))
                    { released = false; break; }
                    await Task.Delay(50);
                }
            }
        }
        return await server && released;
    }

    private async Task<bool> ReleaseServerAsync()
    {
        try { if (app is not null) await app.DisposeAsync(); return true; }
        catch (Exception) { return false; }
    }
}
