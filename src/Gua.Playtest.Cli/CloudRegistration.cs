using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Gua.Playtest.Cli;

// Cloud keeps one live grant per registration. Hold the cross-process lock through the response.
internal static class CloudRegistration
{
    static FileStream OpenLock(string target, string purpose)
    {
        var directory = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gua.Playtest", "registration-locks"));
        var path = Path.Combine(directory.FullName, target.Split('/')[^1] + purpose + ".lock");
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    internal static FileStream? TryLock(string target, string purpose)
    {
        try { return OpenLock(target, purpose); }
        catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { return null; }
    }

    internal static async Task<FileStream> LockAsync(string target, CancellationToken ct, string purpose = ".token")
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (TryLock(target, purpose) is { } owner) return owner;
            await Task.Delay(50, ct);
        }
    }

    internal static async Task<(string Runner, string Access)> ExchangeAsync(HttpClient client, Uri root,
        string scope, Func<string> credential, CancellationToken ct)
    {
        using var exchange = new HttpRequestMessage(HttpMethod.Post, new Uri(root, "token?scope=" + scope));
        exchange.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential());
        using var response = await client.SendAsync(exchange, ct);
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException();
        using var grant = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
        var runner = grant.RootElement.GetProperty("id").GetString();
        var access = grant.RootElement.GetProperty("accessToken").GetString();
        if (string.IsNullOrWhiteSpace(runner) || string.IsNullOrWhiteSpace(access)
            || grant.RootElement.GetProperty("scope").GetString() != scope) throw new InvalidDataException();
        return (runner, access);
    }
}
