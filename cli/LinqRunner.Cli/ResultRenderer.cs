using LinqRunner.Results;

namespace LinqRunner.Cli;

/// <summary>How values are written to standard output.</summary>
internal enum OutputFormat
{
    Text,
    Markdown,
    Csv,
}

/// <summary>Writes an execution result: values to stdout in the chosen format, problems to stderr.</summary>
internal static class ResultRenderer
{
    [ThreadStatic]
    private static OutputFormat format;

    private const int MaxCellWidth = 60;

    public static void Render(ExecuteResult result, string scriptName, bool showSql, bool verbose, TextWriter output, TextWriter error, OutputFormat outputFormat = OutputFormat.Text)
    {
        format = outputFormat;
        if (!string.IsNullOrEmpty(result.Output))
        {
            // Console output is free text: fence it in Markdown so its layout survives, and keep it out
            // of CSV, where it would not parse.
            var console = format == OutputFormat.Csv ? error : output;
            if (format == OutputFormat.Markdown)
            {
                console.WriteLine("```text");
            }

            console.Write(result.Output);
            if (!result.Output.EndsWith('\n'))
            {
                console.WriteLine();
            }

            if (format == OutputFormat.Markdown)
            {
                console.WriteLine("```");
                console.WriteLine();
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
                output.WriteLine(format switch
                {
                    OutputFormat.Markdown => $"**{dump.Label}**{Environment.NewLine}",
                    OutputFormat.Csv => $"# {dump.Label}",
                    _ => $"{dump.Label}:",
                });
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
            if (format == OutputFormat.Markdown && commands.Count > 0)
            {
                error.WriteLine("```sql");
            }

            foreach (var command in commands)
            {
                error.WriteLine($"-- SQL #{command.Order}" + (command.ElapsedMs is { } ms ? $" ({ms} ms)" : string.Empty));
                error.WriteLine(command.Text.TrimEnd());
                foreach (var parameter in command.Parameters ?? [])
                {
                    error.WriteLine($"--   {parameter.Name} = {parameter.Value ?? "NULL"}");
                }
            }

            if (format == OutputFormat.Markdown && commands.Count > 0)
            {
                error.WriteLine("```");
            }
        }

        // Printed even under --quiet: these change what an empty result means.
        foreach (var note in result.Notes ?? [])
        {
            error.WriteLine($"note: {note}");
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
            case "object" when format != OutputFormat.Text:
                WriteGrid(
                    ["Property", "Value"],
                    (node.Properties ?? []).Select(property => (IReadOnlyList<string>)[property.Name, property.Value ?? "null"]).ToList(),
                    output);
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
        if (format != OutputFormat.Text)
        {
            var cells = (node.Rows ?? []).Select(row => (IReadOnlyList<string>)row.Select(cell => cell ?? "null").ToList()).ToList();
            WriteGrid(columns, cells, output);
            if (format == OutputFormat.Markdown)
            {
                output.WriteLine();
                output.WriteLine(node.Truncated == true
                    ? $"_First {cells.Count} rows shown; raise --limit to see more._"
                    : $"_{cells.Count} {(cells.Count == 1 ? "row" : "rows")}_");
            }

            return;
        }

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

    private static void WriteGrid(IReadOnlyList<string> columns, IReadOnlyList<IReadOnlyList<string>> rows, TextWriter output)
    {
        if (format == OutputFormat.Csv)
        {
            static string Field(string value) =>
                value.IndexOfAny([',', '"', '\n', '\r']) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
            output.WriteLine(string.Join(",", columns.Select(Field)));
            foreach (var row in rows)
            {
                output.WriteLine(string.Join(",", row.Select(Field)));
            }

            return;
        }

        // A pipe or a line break inside a cell would end the cell or the row.
        static string Cell(string value) => value.ReplaceLineEndings("<br>").Replace("|", "\\|");
        if (columns.Count == 0)
        {
            return;
        }

        output.WriteLine("| " + string.Join(" | ", columns.Select(Cell)) + " |");
        output.WriteLine("|" + string.Concat(columns.Select(_ => " --- |")));
        foreach (var row in rows)
        {
            output.WriteLine("| " + string.Join(" | ", row.Select(Cell)) + " |");
        }
    }

    private static string Flatten(string text) => text.ReplaceLineEndings(" ");

    private static string Clip(string text) => text.Length <= MaxCellWidth ? text : text[..(MaxCellWidth - 1)] + "…";
}
