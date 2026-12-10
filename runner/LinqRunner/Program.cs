using LinqRunner.Rpc;

// The runner is the execution engine. As a process it speaks JSON-RPC over stdio, which is how the
// VS Code extension drives it. To run a script from a terminal, use the command-line tool in cli/,
// which hosts this same engine in-process.

if (args.Length > 0)
{
    await Console.Error.WriteLineAsync(
        "LinqRunner is the JSON-RPC engine and takes no arguments. " +
        "To run a script from a terminal, use the linqrunner command-line tool (cli/).");
    return 2;
}

await RpcHost.RunAsync();
return 0;
