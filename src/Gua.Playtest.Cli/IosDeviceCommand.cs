using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Gua.Playtest.GuaIntegration;
using Gua.Playtest.Runner.Preparation;

namespace Gua.Playtest.Cli;

internal static class IosDeviceCommand
{
    internal sealed record Choice(Guid Id, string Name);

    internal static Choice[] Devices(JsonElement document)
    {
        var devices = new List<Choice>();
        foreach (var row in document.GetProperty("result").GetProperty("devices").EnumerateArray())
        {
            var hardware = row.GetProperty("hardwareProperties");
            if (!Has(hardware, "platform", "iOS") || !Has(hardware, "reality", "physical") ||
                !row.TryGetProperty("connectionProperties", out var connection) || !Has(connection, "pairingState", "paired")) continue;
            var id = row.GetProperty("identifier").GetGuid();
            var label = row.GetProperty("deviceProperties").GetProperty("name").GetString() ?? "";
            devices.Add(new(id, new string(label.Where(c => !char.IsControl(c)).Take(80).ToArray())));
        }
        return devices.ToArray();
    }

    private static bool Has(JsonElement element, string field, string value) =>
        element.TryGetProperty(field, out var item) && item.ValueKind == JsonValueKind.String && item.ValueEquals(value);

    internal static Choice Select(Choice[] devices, string input) =>
        int.TryParse(input, out var index) && index >= 1 && index <= devices.Length ? devices[index - 1] :
        throw new InvalidDataException("InvalidDeviceSelection");

    private static async Task<Choice[]> DiscoverAsync(CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("gua-devices-");
        var file = Path.Combine(temp.FullName, "devices.json");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            await LocalToolProcess.RunAsync("/usr/bin/xcrun", ["devicectl", "list", "devices", "--json-output", file], deadline.Token);
            using var stream = File.OpenRead(file);
            if (stream.Length > 4 * 1024 * 1024) throw new InvalidDataException("DeviceDiscoveryFailed");
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            return Devices(doc.RootElement);
        }
        finally { File.Delete(file); temp.Delete(); }
    }

    private static string Prompt(TextWriter diagnostics, string text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        diagnostics.Write(text + " ");
        return Console.ReadLine()?.Trim() ?? throw new EndOfStreamException();
    }

    // Darwin's readpassphrase disables echo before writing its prompt and restores the terminal on return.
    // One extra character distinguishes overlong input from a valid 64-byte key.
    [DllImport("/usr/lib/libSystem.B.dylib", EntryPoint = "readpassphrase")]
    private static extern IntPtr ReadPassphrase([MarshalAs(UnmanagedType.LPUTF8Str)] string prompt,
        [Out] byte[] buffer, nuint size, int flags);

    private static void ReadKey(byte[] key, CancellationToken token)
    {
        var input = new byte[66];
        try
        {
            token.ThrowIfCancellationRequested();
            const int requireTty = 0x02;
            if (ReadPassphrase("端末の共有キー (非表示): ", input, (nuint)input.Length, requireTty) == IntPtr.Zero ||
                Array.IndexOf(input, (byte)0) != key.Length || !RuntimeNetworkObservation.ValidKey(input.AsSpan(0, key.Length)))
                throw new InvalidDataException("InvalidRuntimeKey");
            input.AsSpan(0, key.Length).CopyTo(key);
        }
        finally { CryptographicOperations.ZeroMemory(input); }
    }
    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken ct)
    {
        Task<int> Result(string code, int exit = 2) => CommandOutput.WriteAsync(output, diagnostics, json,
            exit == 0 ? "CommandSucceeded" : exit == 4 ? "Interrupted" : "Invalid", code, exit);
        if (args is not ["device", var action, var name, "--ios"] || action is not ("add" or "update") || !IosDeviceRegistry.ValidName(name))
            return await Result("InvalidDeviceArguments");
        if (!OperatingSystem.IsMacOS()) return await Result("MacXcodeRequired");
        if (Console.IsInputRedirected) return await Result("InteractiveTerminalRequired");
        try
        {
            var devices = await DiscoverAsync(ct);
            if (devices.Length == 0) return await Result("NoPairedIosDevice");
            for (int i = 0; i < devices.Length; i++) diagnostics.WriteLine($"{i + 1}. {devices[i].Name} ({devices[i].Id:D})");
            var choice = Select(devices, Prompt(diagnostics, "端末番号:", ct));
            var endpoint = Prompt(diagnostics, "ゲームの接続 URL:", ct);
            var isolated = endpoint.StartsWith("ws://", StringComparison.Ordinal) &&
                Prompt(diagnostics, "信頼済みの隔離 LAN で平文 WS を許可する場合は yes:", ct) == "yes";
            var build = Prompt(diagnostics, "期待ビルド ID:", ct);
            var root = Path.GetFullPath(Prompt(diagnostics, "Scenario・Environment・結果保存先を許可するルート:", ct));
            var env = Path.GetFullPath(Prompt(diagnostics, "既存の Environment ファイル:", ct));
            var runs = Path.GetFullPath(Prompt(diagnostics, "既存の結果保存ディレクトリ:", ct));
            var settings = new IosDeviceSettings(choice.Id, endpoint, isolated, build, env, runs, root, Guid.Empty);
            var key = new byte[64];
            try
            {
                ReadKey(key, ct);
                using var reservation = DeviceReservation.Acquire(choice.Id);
                await IosDeviceRegistry.Local.RegisterAsync(name, action == "update", settings, key,
                    RuntimeKeychain.Store, RuntimeKeychain.Forget, ct);
            }
            finally { CryptographicOperations.ZeroMemory(key); }
            return await Result("DeviceRegistered", 0);
        }
        catch (PreparationException e) when (e.Code == PreparationCode.Busy) { return await Result("DeviceBusy"); }
        catch (OperationCanceledException) { return ct.IsCancellationRequested ? await Result("Interrupted", 4) : await Result("DeviceTimeout"); }
        catch (InvalidDataException e) when (e.Message is "RuntimeBuildMismatch" or "RuntimeAuthenticationFailed" or
            "RuntimeResponseInvalid" or "RuntimeHandshakeInterrupted" or
            "DeviceAlreadyRegistered" or "DeviceNotRegistered" or "DeviceIdentityMismatch" or "DeviceEnvironmentMismatch" or
            "InvalidRuntimeKey" or "InvalidDeviceSelection" or "RuntimeKeyStoreUnavailable" or "InvalidDevicePaths") { return await Result(e.Message); }
        catch (Exception e) when (e is WebSocketException or HttpRequestException) { return await Result("RuntimeConnectionFailed"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or
            KeyNotFoundException or FormatException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return await Result("DeviceRegistrationFailed"); }
    }
}
