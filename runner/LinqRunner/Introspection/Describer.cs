using System.Reflection;
using System.Text;
using LinqRunner.Data;

namespace LinqRunner.Introspection;

/// <summary>
/// Describes what a script can use: the application's public types, the DbContext's sets, and the
/// registered services. It exists so the author of a script (often an AI agent) can look names up
/// instead of guessing them. Called from a generated script, so it sees exactly what a script sees.
/// </summary>
public static class Describer
{
    private const int MaxTypesPerNamespace = 40;
    private const int MaxMatches = 12;

    // Past these sizes the overview names things without detailing them, so that it stays short
    // enough to read whole in a large solution. The detail is one --describe-type away.
    private const int MaxTypesListed = 150;
    private const int MaxSetsWithColumns = 30;
    private const int MinFamilySize = 6;

    private static readonly HashSet<string> NoiseMethods = new(StringComparer.Ordinal)
    {
        "Equals", "GetHashCode", "ToString", "GetType", "Deconstruct", "PrintMembers", "<Clone>$",
    };

    public static string Describe(string[] assemblyPaths, string? typeFilter, object? db, IServiceProvider? services)
    {
        var assemblies = ApplicationAssemblies(assemblyPaths);
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(typeFilter))
        {
            DescribeTypes(text, typeFilter.Trim(), assemblies);
            return text.ToString().TrimEnd();
        }

        text.AppendLine("Globals");
        text.AppendLine(db is null ? "  Db        not available (add @context)" : $"  Db        {Name(db.GetType(), full: true)}");
        text.AppendLine(services is null ? "  Services  not available (add @host or @service)" : "  Services  IServiceProvider (scoped)");

        if (db is not null)
        {
            DescribeContext(text, db.GetType());
        }

        if (services is not null)
        {
            DescribeServices(text, assemblies);
        }

        text.AppendLine();
        text.AppendLine("Types (public, by namespace)");
        var types = assemblies.SelectMany(PublicTypes).Where(type => !type.IsNested).ToList();
        if (types.Count == 0)
        {
            text.AppendLine("  none: no application assembly is referenced (add @project or @assembly)");
        }

        var compact = types.Count > MaxTypesListed;
        foreach (var group in types.GroupBy(type => type.Namespace ?? "(global)").OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            if (compact)
            {
                text.AppendLine($"  {group.Key}  ({group.Count()})");
                continue;
            }

            var names = group.Select(type => Name(type)).OrderBy(name => name, StringComparer.Ordinal).ToList();
            var shown = string.Join(", ", names.Take(MaxTypesPerNamespace));
            text.AppendLine($"  {group.Key}: {shown}" + (names.Count > MaxTypesPerNamespace ? $", ... (+{names.Count - MaxTypesPerNamespace})" : string.Empty));
        }

        text.AppendLine();
        if (compact)
        {
            text.AppendLine($"{types.Count} types, so only the namespaces are listed. Types in a namespace: --describe-type <Namespace>");
        }

        text.Append("Members of a type: --describe-type <name> (repeatable)");
        return text.ToString();
    }

    private static void DescribeContext(StringBuilder text, Type contextType)
    {
        text.AppendLine();
        text.AppendLine($"Db sets ({Name(contextType)})");
        var sets = contextType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.PropertyType.IsGenericType && property.PropertyType.GetGenericTypeDefinition().Name == "DbSet`1")
            .OrderBy(property => property.Name, StringComparer.Ordinal)
            .ToList();
        if (sets.Count == 0)
        {
            text.AppendLine("  none declared as properties; use Db.Set<T>()");
        }

        foreach (var set in sets)
        {
            var entity = set.PropertyType.GetGenericArguments()[0];
            if (sets.Count > MaxSetsWithColumns)
            {
                text.AppendLine($"  Db.{set.Name}  ({Name(entity)})");
                continue;
            }

            var columns = entity.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(property => property.GetIndexParameters().Length == 0)
                .Select(property => $"{property.Name}: {Name(property.PropertyType)}");
            text.AppendLine($"  Db.{set.Name}  ({Name(entity)})  {string.Join(", ", columns)}");
        }

        if (sets.Count > MaxSetsWithColumns)
        {
            text.AppendLine($"  {sets.Count} sets, so columns are left out. Columns of one: --describe-type <Entity>");
        }
    }

    private static void DescribeServices(StringBuilder text, IReadOnlyList<Assembly> assemblies)
    {
        text.AppendLine();
        text.AppendLine("Services (application types; resolve with Services.GetRequiredService<T>())");
        var owned = new HashSet<Assembly>(assemblies);
        var registered = ServiceHost.RegisteredServices;
        var mine = registered
            .Where(service => Owns(owned, service.ServiceType) || (service.ImplementationType is not null && Owns(owned, service.ImplementationType)))
            .ToList();

        // A library that registers one implementation per message, validator, or example type
        // (MediatR handlers, FluentValidation validators, Swagger examples) can add hundreds of lines
        // that bury the application's own services. Each such family becomes one line.
        var families = mine
            .Where(service => Family(owned, service.ServiceType) is not null)
            .GroupBy(service => Family(owned, service.ServiceType)!)
            .Where(group => group.Count() >= MinFamilySize)
            .ToDictionary(group => group.Key, group => group.ToList());
        // The same classes are often registered under their own type as well.
        var folded = families.Values.SelectMany(group => group)
            .Select(service => service.ImplementationType)
            .Where(type => type is not null)
            .ToHashSet();

        var lines = mine
            .Where(service => Family(owned, service.ServiceType) is not { } family || !families.ContainsKey(family))
            .Where(service => !(folded.Contains(service.ServiceType) && (service.ImplementationType is null || service.ImplementationType == service.ServiceType)))
            .Select(ServiceLine)
            .Distinct()
            .OrderBy(line => line[12..], StringComparer.Ordinal)
            .ToList();
        foreach (var line in lines)
        {
            text.AppendLine(line);
        }

        foreach (var (family, members) in families.OrderBy(pair => pair.Key.Name, StringComparer.Ordinal))
        {
            text.AppendLine($"  {members.Count} x     {Name(family)}  (list them: --describe-type {StripArity(family.Name)})");
        }

        if (mine.Count == 0)
        {
            text.AppendLine("  none of the application's own types are registered");
        }

        text.AppendLine($"  (+{registered.Count - mine.Count} framework and library registrations)");
    }

    private static string ServiceLine(ServiceHost.RegisteredService service) =>
        $"  {service.Lifetime,-9} {Name(service.ServiceType)}" +
        (service.ImplementationType is null || service.ImplementationType == service.ServiceType ? string.Empty : $"  ->  {Name(service.ImplementationType)}");

    // A generic interface or base class from a library, as its open definition: IRequestHandler<,>.
    private static Type? Family(HashSet<Assembly> owned, Type serviceType) =>
        serviceType.IsGenericType && !Owns(owned, serviceType.GetGenericTypeDefinition()) ? serviceType.GetGenericTypeDefinition() : null;

    // Under --describe-type: what is registered for this type, or for a generic type's closed forms.
    private static void DescribeRegistrations(StringBuilder text, Type type)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        var registrations = ServiceHost.RegisteredServices
            .Where(service => service.ServiceType == type
                || (service.ServiceType.IsGenericType && service.ServiceType.GetGenericTypeDefinition() == definition))
            .Select(ServiceLine)
            .Distinct()
            .OrderBy(line => line[12..], StringComparer.Ordinal)
            .ToList();
        if (registrations.Count == 0)
        {
            return;
        }

        text.AppendLine($"  registered as a service ({registrations.Count}):");
        foreach (var line in registrations)
        {
            text.AppendLine("  " + line);
        }
    }

    private static bool Owns(HashSet<Assembly> owned, Type type) => owned.Contains(type.Assembly);

    private static void DescribeTypes(StringBuilder text, string filter, IReadOnlyList<Assembly> assemblies)
    {
        // The application's own types first; then anything else that is loaded (a package's type, say).
        var candidates = assemblies.SelectMany(PublicTypes).ToList();

        // A namespace lists its types by name; a trailing dot is accepted.
        var wanted = filter.TrimEnd('.');
        var inNamespace = candidates
            .Where(type => !type.IsNested && string.Equals(type.Namespace, wanted, StringComparison.OrdinalIgnoreCase))
            .Select(type => Name(type))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
        if (inNamespace.Count > 0 && !candidates.Any(type => string.Equals(StripArity(type.Name), filter, StringComparison.OrdinalIgnoreCase)))
        {
            text.AppendLine($"namespace {wanted}  ({inNamespace.Count} types)");
            text.AppendLine("  " + string.Join(", ", inNamespace));
            var children = candidates
                .Where(type => type.Namespace is { } name && name.StartsWith(wanted + ".", StringComparison.OrdinalIgnoreCase))
                .GroupBy(type => type.Namespace!)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => $"{group.Key} ({group.Count()})")
                .ToList();
            if (children.Count > 0)
            {
                text.AppendLine("Namespaces below it: " + string.Join(", ", children));
            }

            return;
        }

        var matches = Match(candidates, filter);
        if (matches.Count == 0)
        {
            var everything = AppDomain.CurrentDomain.GetAssemblies()
                .Where(assembly => !assembly.IsDynamic && !assemblies.Contains(assembly))
                .SelectMany(PublicTypes)
                .ToList();
            matches = Match(everything, filter);
        }

        if (matches.Count == 0)
        {
            text.AppendLine($"No public type matches '{filter}'. Run --describe for the list of types.");
            return;
        }

        foreach (var type in matches.Take(MaxMatches))
        {
            DescribeType(text, type);
            DescribeRegistrations(text, type);
            text.AppendLine();
        }

        if (matches.Count > MaxMatches)
        {
            text.AppendLine($"(+{matches.Count - MaxMatches} more matches: {string.Join(", ", matches.Skip(MaxMatches).Take(20).Select(type => Name(type, full: true)))})");
        }
    }

    private static List<Type> Match(List<Type> types, string filter)
    {
        bool Exact(Type type) =>
            string.Equals(type.FullName, filter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(StripArity(type.Name), filter, StringComparison.OrdinalIgnoreCase);

        var exact = types.Where(Exact).ToList();
        return exact.Count > 0
            ? exact
            : types.Where(type => (type.FullName ?? type.Name).Contains(filter, StringComparison.OrdinalIgnoreCase))
                .OrderBy(type => type.FullName, StringComparer.Ordinal)
                .ToList();
    }

    private static void DescribeType(StringBuilder text, Type type)
    {
        var kind = type.IsEnum ? "enum"
            : type.IsInterface ? "interface"
            : type.IsValueType ? "struct"
            : type.IsAbstract && type.IsSealed ? "static class"
            : type.GetMethod("<Clone>$") is not null ? "record"
            : type.IsAbstract ? "abstract class"
            : "class";
        var bases = new[] { type.BaseType }
            .Where(parent => parent is not null && parent != typeof(object) && parent != typeof(ValueType) && parent != typeof(Enum))
            .Concat(type.GetInterfaces().Except(type.BaseType?.GetInterfaces() ?? []).Where(contract => contract.IsPublic && !contract.Name.StartsWith("IEquatable", StringComparison.Ordinal)))
            .Select(parent => Name(parent!))
            .ToList();
        text.AppendLine($"{kind} {Name(type, full: true)}" + (bases.Count > 0 ? " : " + string.Join(", ", bases) : string.Empty));

        if (type.IsEnum)
        {
            text.AppendLine("  " + string.Join(", ", Enum.GetNames(type)));
            return;
        }

        const BindingFlags Declared = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (var constructor in type.GetConstructors(BindingFlags.Public | BindingFlags.Instance))
        {
            // A record's copy constructor takes its own type; nobody calls it by hand.
            if (constructor.GetParameters() is [var only] && only.ParameterType == type)
            {
                continue;
            }

            text.AppendLine($"  new({Parameters(constructor.GetParameters())})");
        }

        foreach (var property in type.GetProperties(Declared).Where(property => property.Name != "EqualityContract"))
        {
            var accessor = property.GetMethod ?? property.SetMethod;
            text.AppendLine($"  {(accessor?.IsStatic == true ? "static " : string.Empty)}{Name(property.PropertyType)} {property.Name}" +
                $" {{ {(property.GetMethod?.IsPublic == true ? "get; " : string.Empty)}{(property.SetMethod?.IsPublic == true ? "set; " : string.Empty)}}}");
        }

        foreach (var field in type.GetFields(Declared).Where(field => !field.IsSpecialName))
        {
            text.AppendLine($"  {(field.IsStatic ? "static " : string.Empty)}{Name(field.FieldType)} {field.Name}");
        }

        foreach (var method in type.GetMethods(Declared).Where(method => !method.IsSpecialName && !NoiseMethods.Contains(method.Name)))
        {
            var generic = method.IsGenericMethodDefinition ? $"<{string.Join(", ", method.GetGenericArguments().Select(argument => argument.Name))}>" : string.Empty;
            text.AppendLine($"  {(method.IsStatic ? "static " : string.Empty)}{Name(method.ReturnType)} {method.Name}{generic}({Parameters(method.GetParameters())})");
        }
    }

    private static string Parameters(ParameterInfo[] parameters) => string.Join(", ", parameters.Select(parameter =>
        $"{Name(parameter.ParameterType)} {parameter.Name}" + (parameter.HasDefaultValue ? $" = {parameter.DefaultValue ?? "null"}" : string.Empty)));

    /// <summary>The assemblies named on the command line, plus the application assemblies they reference
    /// (another project of the same solution, for example), but not framework or package assemblies.</summary>
    private static List<Assembly> ApplicationAssemblies(string[] assemblyPaths)
    {
        var loaded = AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => !assembly.IsDynamic)
            .GroupBy(assembly => assembly.GetName().Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var projectNames = assemblyPaths
            .Select(Path.GetDirectoryName)
            .Where(directory => directory is not null && Directory.Exists(directory))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(directory => Directory.EnumerateFiles(directory!, "*.pdb"))
            .Select(Path.GetFileNameWithoutExtension)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = new List<Assembly>();
        var queue = new Queue<string>(assemblyPaths.Select(path => Path.GetFileNameWithoutExtension(path)));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (queue.Count > 0)
        {
            var name = queue.Dequeue();
            if (!seen.Add(name) || !loaded.TryGetValue(name, out var assembly))
            {
                continue;
            }

            result.Add(assembly);

            // A project reference is built into the same folder with its symbols; packages are not.
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name is { } referenced && projectNames.Contains(referenced))
                {
                    if (!loaded.ContainsKey(referenced))
                    {
                        try
                        {
                            loaded[referenced] = Assembly.Load(reference);
                        }
                        catch
                        {
                            continue;
                        }
                    }

                    queue.Enqueue(referenced);
                }
            }
        }

        return result;
    }

    private static IEnumerable<Type> PublicTypes(Assembly assembly)
    {
        Type[] types;
        try
        {
            types = assembly.GetExportedTypes();
        }
        catch
        {
            return [];
        }

        return types.Where(type => !type.Name.StartsWith('<'));
    }

    private static string StripArity(string name) => name.IndexOf('`') is var tick and >= 0 ? name[..tick] : name;

    private static string Name(Type type, bool full = false)
    {
        if (type.IsByRef)
        {
            return "ref " + Name(type.GetElementType()!);
        }

        if (type.IsArray)
        {
            return Name(type.GetElementType()!) + "[]";
        }

        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return Name(underlying) + "?";
        }

        var keyword = Type.GetTypeCode(type) switch
        {
            _ when type.IsEnum => null,
            TypeCode.Boolean => "bool",
            TypeCode.Byte => "byte",
            TypeCode.Char => "char",
            TypeCode.Decimal => "decimal",
            TypeCode.Double => "double",
            TypeCode.Int16 => "short",
            TypeCode.Int32 => "int",
            TypeCode.Int64 => "long",
            TypeCode.Single => "float",
            TypeCode.String => "string",
            _ => type == typeof(void) ? "void" : type == typeof(object) ? "object" : null,
        };
        if (keyword is not null)
        {
            return keyword;
        }

        var name = full && !type.IsGenericParameter && type.Namespace is { Length: > 0 } ? $"{type.Namespace}.{StripArity(type.Name)}" : StripArity(type.Name);
        if (type.IsNested && !type.IsGenericParameter && type.DeclaringType is { } outer)
        {
            name = $"{Name(outer, full)}.{StripArity(type.Name)}";
        }

        return type.IsGenericType ? $"{name}<{string.Join(", ", type.GetGenericArguments().Select(argument => Name(argument)))}>" : name;
    }
}
