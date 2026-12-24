using Aronia.Cli;

if (args is ["__dev-group", "--", var file, .. var arguments])
{
    return await Aronia.Cli.Commands.DevCommand.RunInOwnGroupAsync(file, arguments).ConfigureAwait(false);
}
return await AroniaCli.RunAsync(args, CliContext.FromConsole()).ConfigureAwait(false);
