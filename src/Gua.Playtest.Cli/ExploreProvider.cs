using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Gua.Playtest.Core.Contracts;
using Gua.Playtest.Planners.Live;

namespace Gua.Playtest.Cli;

internal static class ExploreProvider
{
    internal static (bool Live, CodexLaunch? Codex) Select(Dictionary<string, List<string>> options)
    {
        if (options.GetValueOrDefault("--provider") is not [var provider])
            throw new InvalidDataException("PlannerProviderRequired");
        var codex = CodexLaunch.Parse(options);
        if (codex is not null) return (false, codex);
        if (provider == LivePlanner.Model)
        {
            if (options.GetValueOrDefault("--share-video") is not ["player"] ||
                options.GetValueOrDefault("--live-key-source") is not ["stdin"])
                throw new InvalidDataException("LiveConsentRequired");
            if (options.ContainsKey("--network-profile") || options.ContainsKey(ApprovedUiSetup.AttachOption))
                throw new InvalidDataException("RuntimeArgumentsInvalid");
            return (true, null);
        }
        if (options.ContainsKey("--share-video") || options.ContainsKey("--live-key-source"))
            throw new InvalidDataException("RuntimeArgumentsInvalid");
        if (provider != "scripted") throw new InvalidDataException("PlannerProviderInvalid");
        return (false, null);
    }

    internal static void Validate(ScenarioDocument scenario, EnvironmentDocument environment, List<string> targets, bool codex = false)
    {
        if (targets.Count is < 1 or > 16 || targets.Count != targets.Distinct(StringComparer.Ordinal).Count() ||
            targets.Count * 2 > environment.Limits.MaxObservationNodes ||
            scenario.Goal.Success is null || scenario.Checkpoints?.Any(point => point.UseForStagnation) != true ||
            environment.Profile != "Player")
            throw new InvalidDataException(codex ? "CodexScenarioInvalid" : "LiveScenarioInvalid");
        // Only intentionally public text belongs here. This guard catches
        // common pasted credentials, not arbitrary secrets in user content.
        var publicText = targets.Append(scenario.Goal.Objective);
        if (codex && scenario.GetPlannerCheckpoints() is { } checkpoints)
            publicText = publicText.Concat(checkpoints.SelectMany(c => new[] { c.Id, c.Name }));
        if (publicText.Any(LooksPrivate))
            throw new InvalidDataException(codex ? "CodexPrivateInput" : "LivePrivateInput");
    }

    internal static bool LooksPrivate(string text) => Regex.IsMatch(text,
        @"sk-[a-z0-9_-]{16,}|bearer\s+\S+|(?:api[_-]?key|authorization|password)\s*[:=]",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static async Task<string> ReadKeyAsync(Stream input, CancellationToken token)
    {
        // A single bounded ASCII value followed by EOF, never a CLI value,
        // child environment setting, Scenario field or browser credential.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var bytes = new byte[4099];
        try
        {
            var count = await input.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token).AsTask().WaitAsync(timeout.Token);
            var key = Encoding.ASCII.GetString(bytes, 0, count);
            if (key.EndsWith("\r\n", StringComparison.Ordinal)) key = key[..^2];
            else if (key.EndsWith('\n')) key = key[..^1];
            if (key.Length is >= 19 and <= 4096 && key.StartsWith("sk-", StringComparison.Ordinal) &&
                key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')) return key;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        throw new InvalidDataException("LiveCredentialRequired");
    }
}
