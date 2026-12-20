using TsqlScout.Cli;

return await Capabilities.TryRunAsync(args) ?? await CliApplication.RunAsync(args);
