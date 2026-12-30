using System.CommandLine;
using Aronia.Cli.Commands;
using Aronia.Cli.Host;
using Aronia.Cli.Output;

namespace Aronia.Cli.Mcp;

/// <summary><c>aronia mcp</c>: the MCP server over stdio, signed in with the agent's token for the environment.</summary>
internal static class McpCommand
{
    public static Command Create(CliContext context, Func<Command> root)
    {
        var command = new Command("mcp",
            "Serve the MCP tools over stdio for coding agents (find, read and update entries, changesets, preview links, schema status, codegen), calling the environment's Authoring API with the agent's token.");
        command.SetAction(async (parse, cancellationToken) =>
        {
            // stdout carries the protocol: everything else (problems, notes) goes to stderr.
            var side = new CliContext
            {
                Out = context.Error,
                Error = context.Error,
                IsTerminal = false,
                IsInteractive = false,
                WorkingDirectory = context.WorkingDirectory,
                GetEnvironmentVariable = context.GetEnvironmentVariable,
                CreateHttpHandler = context.CreateHttpHandler,
                HttpTimeout = context.HttpTimeout,
                ConfirmationTimeout = context.ConfirmationTimeout,
                Delay = context.Delay,
            };
            var output = new CliOutput(side, OutputFormat.Json);
            return await CliRunner.RunAsync(output, async () =>
            {
                using var connection = Connection.Open(side, output, parse.GetValue(Common.Env), agent: true);
                var server = new McpServer(connection, context.In, context.Out, side, root);
                return await server.RunAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        });
        return command;
    }
}
