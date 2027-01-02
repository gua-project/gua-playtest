using Gua.Playtest.Cli;

using var cancellation = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
if (args is ["--qa-build-host"] && Console.IsInputRedirected)
    return await BuildCommand.RunProviderAsync(cancellation.Token);
if (args is ["--qa-ios-install-host"] && Console.IsInputRedirected)
    return await IosProductInstaller.RunAsync(cancellation.Token);
var terminal = !Console.IsInputRedirected && !Console.IsOutputRedirected && !Console.IsErrorRedirected;
if (terminal && OperatingSystem.IsWindows()) Console.OutputEncoding = new System.Text.UTF8Encoding(false);
return await CliEntry.ExecuteAsync(args, Console.Out, Console.Error, cancellation.Token, terminal ? Console.In : null);
