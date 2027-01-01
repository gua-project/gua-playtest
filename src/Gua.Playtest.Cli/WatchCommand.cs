using System.Text.Json;

namespace Gua.Playtest.Cli;

internal static class WatchCommand
{
    internal static async Task<int> ExecuteAsync(string[] args, TextWriter output, TextWriter diagnostics,
        bool json, CancellationToken token)
    {
        if (json)
            return await CommandOutput.WriteAsync(output, diagnostics, true, "Invalid", "WatchJsonRequiresJsonLines", 2);

        bool lines = args.Contains("--jsonl");
        long sequence = 0;
        async Task Emit(string name, string document)
        {
            using var result = JsonDocument.Parse(document);
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                version = 1, sequence = ++sequence, @event = name, result = result.RootElement
            }));
            await output.FlushAsync();
        }
        async Task<int> Stop(string code, int exit = 2)
        {
            string status = exit == 4 ? "Interrupted" : "Invalid";
            if (!lines) return await CommandOutput.WriteAsync(output, diagnostics, false, status, code, exit);
            await Emit("stopped", CommandOutput.Serialize(status, code));
            return exit;
        }

        var request = args.Where(a => a is not ("--watch" or "--jsonl" or "--diagnostics")).ToArray();
        if (args.Count(a => a == "--watch") != 1 || args.Count(a => a == "--jsonl") > 1 ||
            args.Count(a => a == "--diagnostics") > 1)
            return await Stop("WatchArgumentsRequired");
        ValidationInputs inputs;
        try
        {
            static bool PathArgument(string value) =>
                !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal);
            if (request is ["validate", "--allow-root", var root, var file] && PathArgument(root) && PathArgument(file))
                inputs = ValidationInputs.Watch(root, file);
            else if (request is ["validate", "--allow-root", var allowed, "--project", var project] &&
                PathArgument(allowed) && PathArgument(project))
                inputs = ValidationInputs.Watch(allowed, project);
            else if (AnalysisCommand.Options.Parse(request) is { } catalog)
                inputs = ValidationInputs.Watch(catalog.Root, catalog.Input, catalog.Catalog, catalog.Environment);
            else return await Stop("WatchArgumentsRequired");
        }
        catch (Exception) { return await Stop("InvalidAllowedRoots"); }

        // Reuse the exact offline validation path. Each event replaces the entire previous
        // snapshot, including deleted project entries and diagnostics that have been fixed.
        try
        {
            string[] validation = [.. request, "--diagnostics"];
            bool confirmingError = false;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                inputs.BeginPass();
                using var result = new StringWriter();
                using var errors = new StringWriter();
                var exit = await ValidationCommand.ExecuteAsync(validation, result, errors, lines, token, inputs);
                if (exit == 4 || token.IsCancellationRequested) return await Stop("validation-interrupted", 4);
                // A save may replace a dependency, or block only the actual read
                // between two successful probes. Confirm errors once so persistent
                // missing or malformed files still produce a snapshot.
                var changed = inputs.Changed(token);
                if (changed || (exit != 0 && !confirmingError))
                {
                    confirmingError = !changed;
                    await Task.Delay(100, token);
                    continue;
                }
                confirmingError = false;
                if (lines) await Emit("snapshot", result.ToString());
                else
                {
                    await output.WriteLineAsync($"[snapshot {++sequence}] {result.ToString().TrimEnd()}");
                    await diagnostics.WriteAsync(errors.ToString());
                    await output.FlushAsync();
                }

                // Poll only admitted dependencies, including missing paths. No recursive
                // watcher, directory discovery or observation of unrelated files.
                do { await Task.Delay(350, token); } while (!inputs.Changed(token));
                await Task.Delay(100, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { return await Stop("validation-interrupted", 4); }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        { return await Stop("WatchRootUnavailable"); }
    }
}
