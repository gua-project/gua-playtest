using System.Globalization;
using System.Security.Cryptography;

namespace Gua.Playtest.Cli;

internal sealed class MenuPrompts(TextReader input, TextWriter display, CancellationToken token)
{
    internal sealed class Back : Exception;
    internal sealed class Quit : Exception;

    internal void Show(string line) => display.WriteLine(line);

    internal async Task<string> Ask(string label, string? fallback = null, Func<string, bool>? valid = null,
        bool preserveWhitespace = false)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            display.Write(label + (fallback is null ? "" : fallback == "" ? " [省略可]" : $" [{fallback}]") + " > ");
            display.Flush();
            // Console.In's synchronized reader can block the calling thread
            // even when invoking ReadLineAsync. Let Ctrl+C end the CLI promptly.
            var value = await Task.Run(input.ReadLine, token).WaitAsync(token) ?? throw new Quit();
            token.ThrowIfCancellationRequested();
            if (!preserveWhitespace) value = value.Trim();
            if (value == ":q") throw new Quit();
            if (value == ":back") throw new Back();
            if (value.Length == 0 && fallback is not null) value = fallback;
            if ((value.Length != 0 || fallback == "") && value.Length <= 4096 && !value.Any(char.IsControl)
                && (valid is null || valid(value))) return value;
            Show("入力を確認してください。:back で戻れます。");
        }
    }

    internal async Task<int> Choose(string title, params string[] choices)
    {
        Show("\n" + title);
        for (var index = 0; index < choices.Length; index++) Show($"  {index + 1}  {choices[index]}");
        if (choices[^1] != "終了") Show("  0  戻る");
        var selected = await Number("番号", null, 0, choices.Length);
        if (selected == 0) throw new Back();
        return selected;
    }

    internal async Task<int> Number(string label, int? fallback, int min, int max) =>
        int.Parse(await Ask(label, fallback?.ToString(CultureInfo.InvariantCulture),
            value => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max),
            CultureInfo.InvariantCulture);

    internal async Task<bool> Confirm(string question) =>
        await Ask(question + " (y/N)", "n", value => value is "y" or "Y" or "n" or "N") is "y" or "Y";

    internal async Task<string> PathInput(string label, string? fallback = null) =>
        CliEntry.Local((await Ask(label, fallback)).Trim('"'));

    internal async Task<string> LiveKeyAsync(CancellationToken cancellation)
    {
        if (Console.IsInputRedirected || !ReferenceEquals(input, Console.In))
            throw new InvalidDataException("LiveCredentialRequired");
        var buffer = new byte[4096];
        try
        {
            display.Write("OpenAI API キー（非表示・今回のみ） > ");
            display.Flush();
            var length = 0;
            var invalid = false;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!Console.KeyAvailable) { await Task.Delay(25, cancellation); continue; }
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter) break;
                if (key.Key == ConsoleKey.Backspace) { if (length > 0) length--; continue; }
                if (length == buffer.Length || key.KeyChar is < '!' or > '~')
                {
                    // Drain the line without echo even on a malformed paste.
                    invalid = true;
                    continue;
                }
                buffer[length++] = (byte)key.KeyChar;
            }
            if (invalid) throw new InvalidDataException("LiveCredentialRequired");
            using var data = new MemoryStream(buffer, 0, length, writable: false);
            return await ExploreProvider.ReadKeyAsync(data, cancellation);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            display.WriteLine();
        }
    }
}
