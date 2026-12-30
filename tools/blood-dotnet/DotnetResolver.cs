using System.Reflection;
using System.Runtime.Loader;
using Blood.Runtime;

namespace Blood.Dotnet;

internal sealed record BoundMethod(
    MethodBase Member,
    Type[] ParameterTypes,
    Type ReturnType,
    int Score,
    bool[]? HasDefault = null,
    object?[]? DefaultValues = null);

internal sealed class DotnetResolver
{
    private static readonly Dictionary<string, Type> RuntimeAliases = new(StringComparer.Ordinal)
    {
        ["Ordering"] = typeof(Ordering),
        ["std.Ordering"] = typeof(Ordering),
        ["std.bytes.Bytes"] = typeof(Bytes),
        ["std.bytes.SpareWriter"] = typeof(SpareWriter),
        ["std.enc"] = typeof(Enc),
        ["std.enc.Case"] = typeof(EncCase),
        ["std.enc.Base64"] = typeof(EncBase64),
        ["std.enc.Base64Mode"] = typeof(EncBase64Mode),
        ["std.enc.Base32"] = typeof(EncBase32),
        ["std.enc.PercentSet"] = typeof(EncPercentSet),
    };

    private readonly List<Assembly> _assemblies = [];
    private readonly Dictionary<string, Type> _typeCache = new(StringComparer.Ordinal);
    private readonly Dictionary<Assembly, HashSet<string>> _assemblyTypeNames = [];
    private bool _frameworkScanned;

    public DotnetResolver(IEnumerable<string> references)
    {
        // Force the framework assemblies most Blood programs use into the loaded set.
        _ = typeof(Console).Assembly;
        _ = typeof(List<>).Assembly;
        _ = typeof(System.Linq.Enumerable).Assembly;
        _ = typeof(System.Text.Json.JsonSerializer).Assembly;
        _ = typeof(System.Text.StringBuilder).Assembly;
        _ = typeof(System.Convert).Assembly;

        foreach (var path in references)
        {
            var full = Path.GetFullPath(path);
            if (!File.Exists(full))
            {
                throw new FileNotFoundException($"referenced .NET assembly not found: {full}", full);
            }

            _assemblies.Add(AssemblyLoadContext.Default.LoadFromAssemblyPath(full));
        }

        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (!assembly.IsDynamic && !_assemblies.Contains(assembly))
            {
                _assemblies.Add(assembly);
            }
        }
    }

    public Type ResolveType(string name, IReadOnlyList<Type>? genericArguments = null)
    {
        var normalized = name.StartsWith("dotnet.", StringComparison.Ordinal)
            ? name["dotnet.".Length..]
            : name;

        if (genericArguments is null or { Count: 0 }
            && RuntimeAliases.TryGetValue(normalized, out var alias))
        {
            return alias;
        }

        if (genericArguments is { Count: > 0 })
        {
            if (normalized is "Box" or "std.Box")
            {
                return typeof(Box<>).MakeGenericType(genericArguments.ToArray());
            }

            var arityName = $"{normalized}`{genericArguments.Count}";
            var open = ResolveOpenType(arityName);
            if (open is null)
            {
                throw new InvalidOperationException($"unknown .NET generic type `{normalized}`");
            }

            return open.MakeGenericType(genericArguments.ToArray());
        }

        return ResolveOpenType(normalized)
            ?? throw new InvalidOperationException($"unknown .NET type `{normalized}`");
    }

    public bool TryResolveType(string name, out Type type)
    {
        var normalized = name.StartsWith("dotnet.", StringComparison.Ordinal)
            ? name["dotnet.".Length..]
            : name;
        if (string.IsNullOrWhiteSpace(normalized)
            || normalized.StartsWith('.')
            || normalized.EndsWith('.'))
        {
            type = null!;
            return false;
        }

        if (RuntimeAliases.TryGetValue(normalized, out var alias))
        {
            type = alias;
            return true;
        }

        var found = ResolveOpenType(normalized);
        if (found is not null)
        {
            type = found;
            return true;
        }

        type = null!;
        return false;
    }

    private Type? ResolveOpenType(string normalized)
    {
        if (_typeCache.TryGetValue(normalized, out var cached))
        {
            return cached;
        }

        var found = SearchLoadedAssemblies(normalized);
        if (found is not null)
        {
            return found;
        }

        if (!_frameworkScanned)
        {
            _frameworkScanned = true;
            LoadFrameworkAssemblies();
            return SearchLoadedAssemblies(normalized);
        }

        return null;
    }

    private Type? SearchLoadedAssemblies(string normalized)
    {
        foreach (var assembly in _assemblies.ToList())
        {
            var direct = assembly.GetType(normalized, throwOnError: false, ignoreCase: false);
            if (direct is not null)
            {
                _typeCache[normalized] = direct;
                return direct;
            }

            // Blood spells nested types with dots; metadata uses '+'.
            var candidate = normalized;
            while (true)
            {
                var dot = candidate.LastIndexOf('.');
                if (dot <= 0)
                {
                    break;
                }

                candidate = candidate[..dot] + "+" + candidate[(dot + 1)..];
                direct = assembly.GetType(candidate, throwOnError: false, ignoreCase: false);
                if (direct is not null)
                {
                    _typeCache[normalized] = direct;
                    return direct;
                }
            }
        }

        return null;
    }

    private void LoadFrameworkAssemblies()
    {
        if (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") is not string tpa)
        {
            return;
        }

        foreach (var path in tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = Path.GetFileName(path);
            if (!name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase)
                && !name.Equals("netstandard.dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var loaded = AssemblyLoadContext.Default.LoadFromAssemblyPath(path);
                if (!_assemblies.Contains(loaded))
                {
                    _assemblies.Add(loaded);
                }
            }
            catch (Exception ex) when (ex is FileLoadException or BadImageFormatException or IOException)
            {
            }
        }
    }

    public BoundMethod BindMethod(
        Type type,
        string name,
        bool isStatic,
        IReadOnlyList<BloodType> arguments,
        IReadOnlyList<Type>? explicitGenericArguments = null)
    {
        var flags = BindingFlags.Public | (isStatic ? BindingFlags.Static : BindingFlags.Instance)
            | BindingFlags.FlattenHierarchy;
        var candidates = type.GetMethods(flags)
            .Where(method => method.Name == name)
            .ToList();

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException($"no .NET method `{type.FullName}.{name}`");
        }

        BoundMethod? best = null;
        var failures = new List<string>();
        foreach (var raw in candidates)
        {
            if (!TryCloseGenericMethod(raw, arguments, explicitGenericArguments, out var method, out var why))
            {
                failures.Add($"{raw}: {why}");
                continue;
            }

            var parameters = method.GetParameters();
            if (parameters.Length < arguments.Count)
            {
                continue;
            }

            var score = 0;
            var ok = true;
            for (var i = 0; i < parameters.Length; i++)
            {
                if (i >= arguments.Count)
                {
                    if (!parameters[i].IsOptional && !parameters[i].HasDefaultValue)
                    {
                        ok = false;
                        break;
                    }

                    score += 1;
                    continue;
                }

                var step = ScoreConversion(arguments[i], parameters[i].ParameterType);
                if (step < 0)
                {
                    ok = false;
                    break;
                }

                score += step;
            }

            if (!ok)
            {
                continue;
            }

            if (raw.IsGenericMethodDefinition)
            {
                score += 2;
            }

            if (best is null || score < best.Score)
            {
                best = new BoundMethod(
                    method,
                    parameters.Select(p => p.ParameterType).ToArray(),
                    method.ReturnType,
                    score,
                    parameters.Select(p => p.IsOptional || p.HasDefaultValue).ToArray(),
                    parameters.Select(p => p.IsOptional || p.HasDefaultValue ? (p.HasDefaultValue ? p.DefaultValue : Type.Missing) : null).ToArray());
            }
        }

        if (best is not null)
        {
            return best;
        }

        var argumentText = string.Join(", ", arguments.Select(TypeSystem.Display));
        var detail = failures.Count > 0 ? $" ({string.Join("; ", failures.Take(3))})" : "";
        throw new InvalidOperationException(
            $"no matching .NET method `{type.FullName}.{name}` for ({argumentText}){detail}");
    }

    public BoundMethod BindConstructor(
        Type type,
        IReadOnlyList<BloodType> arguments)
    {
        var candidates = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        BoundMethod? best = null;
        foreach (var ctor in candidates)
        {
            var parameters = ctor.GetParameters();
            if (parameters.Length < arguments.Count)
            {
                continue;
            }

            var score = 0;
            var ok = true;
            for (var i = 0; i < parameters.Length; i++)
            {
                if (i >= arguments.Count)
                {
                    if (!parameters[i].IsOptional && !parameters[i].HasDefaultValue)
                    {
                        ok = false;
                        break;
                    }

                    score += 1;
                    continue;
                }

                var step = ScoreConversion(arguments[i], parameters[i].ParameterType);
                if (step < 0)
                {
                    ok = false;
                    break;
                }

                score += step;
            }

            if (ok && (best is null || score < best.Score))
            {
                best = new BoundMethod(
                    ctor,
                    parameters.Select(p => p.ParameterType).ToArray(),
                    type,
                    score,
                    parameters.Select(p => p.IsOptional || p.HasDefaultValue).ToArray(),
                    parameters.Select(p => p.IsOptional || p.HasDefaultValue ? (p.HasDefaultValue ? p.DefaultValue : Type.Missing) : null).ToArray());
            }
        }

        if (best is null)
        {
            var argumentText = string.Join(", ", arguments.Select(TypeSystem.Display));
            throw new InvalidOperationException($"no matching .NET constructor `{type.FullName}` for ({argumentText})");
        }

        return best;
    }

    private static bool TryCloseGenericMethod(
        MethodInfo method,
        IReadOnlyList<BloodType> arguments,
        IReadOnlyList<Type>? explicitGenericArguments,
        out MethodInfo closed,
        out string failure)
    {
        if (!method.IsGenericMethodDefinition)
        {
            closed = method;
            failure = "";
            return true;
        }

        var genericParameters = method.GetGenericArguments();
        Type[] typeArguments;
        if (explicitGenericArguments is { Count: > 0 })
        {
            if (explicitGenericArguments.Count != genericParameters.Length)
            {
                closed = method;
                failure = $"expects {genericParameters.Length} generic arguments";
                return false;
            }

            typeArguments = explicitGenericArguments.ToArray();
        }
        else
        {
            var inferred = new Dictionary<string, Type>(StringComparer.Ordinal);
            var parameters = method.GetParameters();
            for (var i = 0; i < parameters.Length && i < arguments.Count; i++)
            {
                InferGeneric(parameters[i].ParameterType, arguments[i], inferred);
            }

            typeArguments = new Type[genericParameters.Length];
            for (var i = 0; i < genericParameters.Length; i++)
            {
                if (!inferred.TryGetValue(genericParameters[i].Name ?? "", out var found))
                {
                    closed = method;
                    failure = $"cannot infer `{genericParameters[i].Name}`";
                    return false;
                }

                typeArguments[i] = found;
            }
        }

        try
        {
            closed = method.MakeGenericMethod(typeArguments);
            failure = "";
            return true;
        }
        catch (Exception ex)
        {
            closed = method;
            failure = ex.Message;
            return false;
        }
    }

    private static void InferGeneric(Type parameterType, BloodType argumentType, Dictionary<string, Type> inferred)
    {
        if (parameterType.IsGenericParameter)
        {
            var clr = argumentType.ClrType;
            if (clr is null)
            {
                return;
            }

            var name = parameterType.Name;
            if (!inferred.ContainsKey(name))
            {
                inferred[name] = clr;
            }

            return;
        }

        if (!parameterType.ContainsGenericParameters)
        {
            return;
        }

        if (parameterType.IsArray && argumentType.Kind == BloodTypeKind.Array && argumentType.Element is not null)
        {
            InferGeneric(parameterType.GetElementType()!, argumentType.Element, inferred);
            return;
        }

        if (parameterType.IsGenericType)
        {
            var parameterArguments = parameterType.GetGenericArguments();
            var parameterDefinition = parameterType.GetGenericTypeDefinition();
            if (argumentType.ClrType is not null && argumentType.Args.Count == 0)
            {
                var match = FindGenericMatch(argumentType.ClrType, parameterDefinition);
                if (match is not null)
                {
                    var matchArguments = match.GetGenericArguments();
                    for (var i = 0; i < parameterArguments.Length && i < matchArguments.Length; i++)
                    {
                        InferGeneric(parameterArguments[i], TypeSystem.FromClrType(matchArguments[i]), inferred);
                    }
                }

                return;
            }

            var argumentChildren = argumentType.Args;
            for (var i = 0; i < parameterArguments.Length && i < argumentChildren.Count; i++)
            {
                InferGeneric(parameterArguments[i], argumentChildren[i], inferred);
            }
        }
    }

    private static Type? FindGenericMatch(Type type, Type definition)
    {
        if (type.IsGenericType && type.GetGenericTypeDefinition() == definition)
        {
            return type;
        }

        foreach (var candidate in type.GetInterfaces())
        {
            if (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == definition)
            {
                return candidate;
            }
        }

        return null;
    }

    public static int ScoreConversion(BloodType from, Type to)
    {
        if (to == typeof(void))
        {
            return -1;
        }

        if (from.Kind == BloodTypeKind.Unit)
        {
            return -1;
        }

        var clrFrom = from.ClrType;
        if (clrFrom is null)
        {
            return to == typeof(object) ? 3 : -1;
        }

        if (clrFrom == to)
        {
            return 0;
        }

        if (clrFrom == typeof(ByteSlice) && to == typeof(byte[]))
        {
            return 1;
        }

        if (to == typeof(object))
        {
            return 4;
        }

        if (from.IsNumeric && IsNumericClr(to))
        {
            return 1;
        }

        if (to.IsAssignableFrom(clrFrom))
        {
            return 2;
        }

        if (to.IsInterface && from.Kind == BloodTypeKind.Dotnet)
        {
            return 3;
        }

        if (typeof(Delegate).IsAssignableFrom(to)
            && from.Kind == BloodTypeKind.Function
            && to.GetMethod("Invoke") is { } invoke)
        {
            var parameters = invoke.GetParameters();
            if (parameters.Length + 1 == from.Args.Count)
            {
                var matches = true;
                for (var i = 0; i < parameters.Length; i++)
                {
                    var actual = from.Args[i].ClrType;
                    if (from.Args[i].Kind == BloodTypeKind.Any)
                    {
                        continue;
                    }

                    if (actual is null || (actual != parameters[i].ParameterType
                                           && !parameters[i].ParameterType.IsAssignableFrom(actual)
                                           && !(from.Args[i].IsNumeric && IsNumericClr(parameters[i].ParameterType))))
                    {
                        matches = false;
                        break;
                    }
                }

                var result = from.Args[^1].ClrType;
                if (matches && (from.Args[^1].Kind == BloodTypeKind.Any || result is not null
                    && (invoke.ReturnType == typeof(void) || invoke.ReturnType.IsAssignableFrom(result))))
                {
                    return 1;
                }
            }
        }

        return -1;
    }

    private static bool IsNumericClr(Type type) =>
        type == typeof(sbyte) || type == typeof(byte)
        || type == typeof(short) || type == typeof(ushort)
        || type == typeof(int) || type == typeof(uint)
        || type == typeof(long) || type == typeof(ulong)
        || type == typeof(float) || type == typeof(double)
        || type == typeof(Half);

    public PropertyInfo? ResolveProperty(Type type, string name, bool isStatic) =>
        type.GetProperty(name, BindingFlags.Public | (isStatic ? BindingFlags.Static : BindingFlags.Instance)
            | BindingFlags.FlattenHierarchy);

    public FieldInfo? ResolveField(Type type, string name, bool isStatic) =>
        type.GetField(name, BindingFlags.Public | (isStatic ? BindingFlags.Static : BindingFlags.Instance)
            | BindingFlags.FlattenHierarchy);

    public IEnumerable<Assembly> Assemblies => _assemblies;
}
