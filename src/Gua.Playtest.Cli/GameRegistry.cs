using System.Text.Json;
using Gua.Playtest.Runner.Artifacts;

namespace Gua.Playtest.Cli;

internal sealed record GameList(int SchemaVersion, string? Selected, GameProfile[] Games)
{
    internal GameProfile Find(string? name) => Games.SingleOrDefault(game => game.Name == (name ?? Selected))
        ?? throw new InvalidDataException("GameNotFound");

    internal void Check()
    {
        if (SchemaVersion != 1 || Games.Length > 64 || Games.Any(game => game is null) ||
            Games.Select(game => game.Name).Distinct(StringComparer.Ordinal).Count() != Games.Length ||
            Selected is not null && !Games.Any(game => game.Name == Selected))
            throw new InvalidDataException("InvalidGameSettings");
        foreach (var game in Games) game.Check();
    }
}

internal sealed class GameRegistry(string directory)
{
    private const int MaxBytes = 1024 * 1024;

    internal static GameRegistry Local
    {
        get
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            if (!Path.IsPathFullyQualified(home)) throw new InvalidDataException("InvalidGameSettings");
            return new(Path.Combine(home, "Gua.Playtest"));
        }
    }

    private string FileName => ArtifactPathAuthority.LocalStorageRoot(Path.Combine(directory, "games.json"));

    internal async Task<GameList> ReadAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = FileName;
        if (!Path.Exists(file)) return new(1, null, []);
        var path = ArtifactPathAuthority.AuthorizeFile(file, [directory], "InvalidGameSettings");
        var list = await AuthoringFiles.ReadAsync<GameList>(path, MaxBytes, token);
        list.Check();
        return list;
    }

    internal async Task ChangeAsync(string action, string name, GameProfile? profile, CancellationToken token)
    {
        if (!GameProfile.ValidName(name)) throw new InvalidDataException("InvalidGameName");
        token.ThrowIfCancellationRequested();
        var file = FileName;
        Directory.CreateDirectory(directory);
        using var owner = new FileStream(ArtifactPathAuthority.LocalStorageRoot(file + ".lock"),
            FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var list = await ReadAsync(token);
        var games = list.Games.ToList();
        int index = games.FindIndex(game => game.Name == name);
        if (action != "add" && index == -1) throw new InvalidDataException("GameNotFound");
        string? selected = name;
        switch (action)
        {
            case "add" when index >= 0: throw new InvalidDataException("GameAlreadyExists");
            case "add": games.Add(profile!); break;
            case "update": games[index] = profile!; break;
            case "use": break;
            case "remove":
                games.RemoveAt(index);
                selected = name == list.Selected ? null : list.Selected;
                break;
            default: throw new InvalidDataException("InvalidConfigArguments");
        }
        var updated = new GameList(1, selected, games.ToArray());
        updated.Check();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(updated, AuthoringFiles.StrictJson);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("InvalidGameSettings");
        var temp = ArtifactPathAuthority.LocalStorageRoot(Path.Combine(directory, Path.GetRandomFileName()));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(temp, options);
        try
        {
            await using (stream) await stream.WriteAsync(bytes, token);
            token.ThrowIfCancellationRequested();
            File.Move(temp, FileName, overwrite: true);
        }
        catch { File.Delete(temp); throw; }
    }

    internal async Task<int> CommandAsync(string[] args, TextWriter output, TextWriter diagnostics, bool json, CancellationToken token)
    {
        if (args is ["config", "list"])
        {
            var list = await ReadAsync(token);
            var games = list.Games.Select(game => new { game.Name, game.Mode, provider = game.Value("--provider") });
            if (json) return await CommandOutput.WriteAsync(output, diagnostics, true, "CommandSucceeded", "GamesListed", 0,
                new { list.Selected, games });
            if (list.Games.Length == 0) await output.WriteLineAsync("未登録です。gua-playtest config からゲームを登録してください。");
            foreach (var game in games)
                await output.WriteLineAsync($"{(game.Name == list.Selected ? "*" : " ")} {game.Name}  {game.provider ?? game.Mode}");
            return 0;
        }
        GameProfile? gameProfile = null;
        if (args is ["config", "add" or "update", var name, .. var options])
            gameProfile = await GameProfile.CreateAsync(name, RunInvocation.Parse(options), token);
        else if (args is not ["config", "use" or "remove", _])
            throw new InvalidDataException("InvalidConfigArguments");
        await ChangeAsync(args[1], args[2], gameProfile, token);
        return await CommandOutput.WriteAsync(output, diagnostics, json, "CommandSucceeded", "GameSettingsUpdated", 0,
            new { action = args[1], name = args[2] });
    }
}
