using Gua.Playtest.Cli;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
if (args is ["--qa-build-host"] && Console.IsInputRedirected)
    return await BuildCommand.RunProviderAsync(cancellation.Token);
if (args is ["--qa-ios-install-host"] && Console.IsInputRedirected)
    return await IosProductInstaller.RunAsync(cancellation.Token);
return await CliApplication.ExecuteAsync(args, Console.Out, Console.Error, cancellation.Token);
