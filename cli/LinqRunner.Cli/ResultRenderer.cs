using LinqRunner.Results;

namespace LinqRunner.Cli;

/// <summary>Writes an execution result as plain text: values to stdout, problems to stderr.</summary>
internal static class ResultRenderer
{
    private const int MaxCellWidth = 60;

    public static void Render(ExecuteResult result, string scriptName, bool showSql, bool verbose, TextWriter output, TextWriter error)
    {
        if (!string.IsNullOrEmpty(result.Output))
        {
            output.Write(result.Output);
            if (!result.Output.EndsWith('\n'))
            {
                output.WriteLine();
            }

            if (result.OutputTruncated == true)
            {
                error.WriteLine("(console output truncated)");
            }
        }

        foreach (var dump in result.Dumps ?? [])
        {
            if (!string.IsNullOrEmpty(dump.Label))
            {
                output.WriteLine($"{dump.Label}:");
            }

            WriteNode(dump.Value, output);
            output.WriteLine();
        }

        if (result.Value is { Kind: not "null" } value)
        {
            WriteNode(value, output);
        }

        if (showSql)
        {
            var commands = (result.Dumps ?? []).SelectMany(dump => dump.SqlCommands ?? [])
                .Concat(result.SqlCommands ?? [])
                .OrderBy(command => command.Order)
                .ToList();
            foreach (var command in commands)
            {
                error.WriteLine($"-- SQL #{command.Order}" + (command.ElapsedMs is { } ms ? $" ({ms} ms)" : string.Empty));
                error.WriteLine(command.Text.TrimEnd());
                foreach (var parameter in command.Parameters ?? [])
                {
                    error.WriteLine($"--   {parameter.Name} = {parameter.Value ?? "NULL"}");
                }
            }
        }

        foreach (var diagnostic in result.Diagnostics ?? [])
        {
            error.WriteLine(
                $"{scriptName}({diagnostic.Line + 1},{diagnostic.Character + 1}): {diagnostic.Severity} {diagnostic.Id}: {diagnostic.Message}");
        }

        if (result.Error is not null)
        {
            WriteError(result.Error, verbose, error);
        }

        if (result.Status == "cancelled")
        {
            error.WriteLine("Cancelled.");
        }

        if (verbose)
        {
            error.WriteLine($"{result.Status} in {result.ElapsedMs} ms");
        }
    }

    private static void WriteError(ErrorInfo info, bool verbose, TextWriter error)
    {
        for (var current = info; current is not null; current = current.Inner)
        {
            error.WriteLine((ReferenceEquals(current, info) ? "error: " : "  caused by: ") + $"{current.Type}: {current.Message}");
            if (verbose && !string.IsNullOrWhiteSpace(current.Stack))
            {
                error.WriteLine(current.Stack);
            }
        }
    }

    private static void WriteNode(ResultNode node, TextWriter output)
    {
        switch (node.Kind)
        {
            case "table":
                WriteTable(node, output);
                break;
            case "object":
                var properties = node.Properties ?? [];
                var width = properties.Count == 0 ? 0 : properties.Max(property => property.Name.Length);
                foreach (var property in properties)
                {
                    output.WriteLine($"{property.Name.PadRight(width)} : {Flatten(property.Value ?? "null")}");
                }

                break;
            case "null":
                output.WriteLine("null");
                break;
            default:
                output.WriteLine(node.Text);
                break;
        }
    }

    private static void WriteTable(ResultNode node, TextWriter output)
    {
        var columns = node.Columns ?? [];
        var rows = (node.Rows ?? [])
            .Select(row => row.Select(cell => Clip(Flatten(cell ?? "null"))).ToList())
            .ToList();

        if (columns.Count > 0)
        {
            var widths = columns.Select((column, index) =>
                Math.Max(column.Length, rows.Count == 0 ? 0 : rows.Max(row => index < row.Count ? row[index].Length : 0))).ToList();
            string Line(IEnumerable<string> cells) =>
                string.Join("  ", cells.Select((cell, index) => cell.PadRight(widths[index]))).TrimEnd();

            output.WriteLine(Line(columns));
            output.WriteLine(Line(widths.Select(width => new string('-', width))));
            foreach (var row in rows)
            {
                output.WriteLine(Line(row));
            }
        }

        output.WriteLine(node.Truncated == true
            ? $"(first {rows.Count} rows shown; raise --limit to see more)"
            : $"({rows.Count} {(rows.Count == 1 ? "row" : "rows")})");
    }

    private static string Flatten(string text) => text.ReplaceLineEndings(" ");

    private static string Clip(string text) => text.Length <= MaxCellWidth ? text : text[..(MaxCellWidth - 1)] + "…";
}
