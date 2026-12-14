using System.Reflection;
using System.Text.RegularExpressions;
using LinqRunner.Loading;
using LinqRunner.Results;

namespace LinqRunner.Introspection;

/// <summary>
/// Says what an empty result may be hiding. A sequence with no rows looks the same whether the data is
/// absent or a global query filter (tenant, soft delete) removed it, and telling the two apart otherwise
/// takes another run.
/// </summary>
public static class ResultHints
{
    public static List<string>? For(ExecuteResult result, object? dbContext, bool filtersBypassed)
    {
        try
        {
            var notes = new List<string>();
            IReadOnlyList<(string Name, string Table, bool Filtered)>? entities = null;

            // A list filled before it was dumped has its SQL recorded apart from it, so all of the
            // script's SQL is looked at together.
            var sql = string.Join("\n", (result.Dumps ?? []).SelectMany(dump => dump.SqlCommands ?? [])
                .Concat(result.SqlCommands ?? [])
                .Select(command => command.Text));
            foreach (var (label, node) in (result.Dumps ?? [])
                .Select(dump => (dump.Label, (ResultNode?)dump.Value))
                .Append((null, result.Value)))
            {
                if (node is not { Kind: "table", RowCount: 0 })
                {
                    continue;
                }

                var subject = string.IsNullOrEmpty(label) ? "0 rows" : $"{label}: 0 rows";
                if (node.Columns is ["Value"] && node.ColumnTypes is ["object"])
                {
                    notes.Add($"{subject}, and the element type is object, so the columns are unknown. A typed list keeps them.");
                }

                if (dbContext is null || sql.Length == 0)
                {
                    continue;
                }

                // Rows of an entity type name the entity outright. A projection does not, so there the
                // tables in the SQL are what is left to go by.
                entities ??= Entities(dbContext);
                var ofEntity = entities.Where(entity => Mentions(node.TypeName ?? string.Empty, entity.Name)).ToList();
                var hit = (ofEntity.Count > 0 ? ofEntity : entities.Where(entity => Mentions(sql, entity.Table)))
                    .Where(entity => entity.Filtered)
                    .Select(entity => entity.Name)
                    .Distinct()
                    .ToList();
                if (hit.Count > 0)
                {
                    notes.Add(filtersBypassed
                        ? $"{subject} even with the global query filter on {string.Join(", ", hit)} bypassed."
                        : $"{subject}, and a global query filter applies to {string.Join(", ", hit)}. --bypass-query-filters runs the query without it.");
                }
            }

            return notes.Count > 0 ? notes : null;
        }
        catch (Exception)
        {
            // A hint is a convenience; never fail a run over it.
            return null;
        }
    }

    // Reflected over the application's own EF Core, like everything else that touches the context.
    private static bool Mentions(string text, string name) =>
        Regex.IsMatch(text, $@"(?<![A-Za-z0-9_]){Regex.Escape(name)}(?![A-Za-z0-9_])", RegexOptions.IgnoreCase);

    private static List<(string Name, string Table, bool Filtered)> Entities(object dbContext)
    {
        var result = new List<(string, string, bool)>();
        var model = dbContext.GetType().GetProperty("Model")?.GetValue(dbContext);
        if (model is null || InterfaceMethod(model, "GetEntityTypes")?.Invoke(model, null) is not System.Collections.IEnumerable entityTypes)
        {
            return result;
        }

        var tableName = UserAssemblyLoader.LoadByName("Microsoft.EntityFrameworkCore.Relational")
            ?.GetType("Microsoft.EntityFrameworkCore.RelationalEntityTypeExtensions")
            ?.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .FirstOrDefault(method => method.Name == "GetTableName" && method.GetParameters().Length == 1);

        foreach (var entity in entityTypes)
        {
            var hasFilter = InterfaceMethod(entity, "GetDeclaredQueryFilters")?.Invoke(entity, null) is System.Collections.IEnumerable filters
                ? filters.Cast<object>().Any()
                : InterfaceMethod(entity, "GetQueryFilter")?.Invoke(entity, null) is not null;
            if (entity.GetType().GetProperty("ClrType")?.GetValue(entity) is not Type clrType)
            {
                continue;
            }

            result.Add((clrType.Name, tableName?.Invoke(null, [entity]) as string ?? clrType.Name, hasFilter));
        }

        return result;
    }

    private static MethodInfo? InterfaceMethod(object instance, string name) =>
        instance.GetType().GetInterfaces()
            .SelectMany(type => type.GetMethods())
            .FirstOrDefault(method => method.Name == name && method.GetParameters().Length == 0);
}
