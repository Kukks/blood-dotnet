using Blood.Runtime;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using MethodBody = Mono.Cecil.Cil.MethodBody;
using ParameterAttributes = Mono.Cecil.ParameterAttributes;

namespace Blood.Dotnet;

internal sealed partial class ManagedCompiler
{
    private int _genericFunctionCounter;
    private int _genericTypeCounter;

    private static BloodType MakeFunctionBloodType(IReadOnlyList<BloodType> parameters, BloodType returnType)
    {
        var clrParameters = parameters.Select(t => t.ClrType ?? typeof(object)).ToList();
        Type? delegateDefinition;
        if (returnType.Kind == BloodTypeKind.Unit)
        {
            if (clrParameters.Count > 16)
            {
                throw new InvalidOperationException("managed backend supports function types up to 16 parameters");
            }

            delegateDefinition = clrParameters.Count == 0
                ? typeof(Action)
                : Type.GetType($"System.Action`{clrParameters.Count}");
        }
        else
        {
            if (clrParameters.Count >= 17)
            {
                throw new InvalidOperationException("managed backend supports function types up to 16 parameters");
            }

            clrParameters.Add(returnType.ClrType ?? typeof(object));
            delegateDefinition = Type.GetType($"System.Func`{clrParameters.Count}");
        }

        if (delegateDefinition is null)
        {
            throw new InvalidOperationException("failed to resolve .NET delegate type");
        }

        var delegateType = clrParameters.Count == 0
            ? delegateDefinition
            : delegateDefinition.MakeGenericType(clrParameters.ToArray());
        return new BloodType(
            BloodTypeKind.Function,
            "fn",
            [.. parameters, returnType],
            ClrType: delegateType);
    }

    private bool TryResolveGenericFunctionCall(
        string name,
        CallExpr call,
        MethodContext context,
        BloodType? expected,
        out FunctionInfo function)
    {
        if (!TryFindGenericFunction(name, context.Namespace, out var template))
        {
            function = null!;
            return false;
        }

        var bindings = InferGenericBindings(template, call, context, expected);
        function = SpecializeGenericFunction(template, bindings);
        return true;
    }

    private bool TryResolveUserMethodCall(
        BloodType receiverType,
        string methodName,
        CallExpr call,
        MethodContext context,
        BloodType? expected,
        out FunctionInfo function)
    {
        if (TryResolveUserMethod(receiverType.Name, methodName, out function))
        {
            return true;
        }

        var owner = receiverType.Name;
        if (_types.TryGetValue(receiverType.Name, out var info) && info.TemplateFullName is not null)
        {
            owner = info.TemplateFullName;
        }

        var ownerLeaf = owner.Split('.').Last();
        foreach (var candidate in new[] { owner + "." + methodName, ownerLeaf + "." + methodName })
        {
            if (!TryFindGenericFunction(candidate, context.Namespace, out var template))
            {
                continue;
            }

            var bindings = InferGenericBindings(template, call, context, expected, receiverType);
            function = SpecializeGenericFunction(template, bindings);
            return true;
        }

        function = null!;
        return false;
    }

    private bool TryFindGenericFunction(string name, string currentNamespace, out FunctionDecl template)
    {
        if (_genericFunctions.TryGetValue(name, out template!))
        {
            return true;
        }

        if (_genericFunctions.TryGetValue(ComposeKey(currentNamespace, name), out template!))
        {
            return true;
        }

        var suffix = "." + name;
        var matches = _genericFunctions.Values.Where(f => ComposeDeclKey(f.Namespace, f.Name).EndsWith(suffix, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1)
        {
            template = matches[0];
            return true;
        }

        template = null!;
        return false;
    }

    private Dictionary<string, TypeNode> InferGenericBindings(
        FunctionDecl template,
        CallExpr call,
        MethodContext context,
        BloodType? expected,
        BloodType? receiverType = null)
    {
        var bindings = new Dictionary<string, TypeNode>(StringComparer.Ordinal);
        for (var i = 0; i < call.TypeArguments.Count && i < template.TypeParameters.Count; i++)
        {
            bindings[template.TypeParameters[i]] = CanonicalTypeNode(
                ResolveType(call.TypeArguments[i], context.Namespace, context.Function.TypeBindings),
                template.Namespace);
        }

        if (expected is not null && template.ReturnType is not null)
        {
            MatchGenericType(template.ReturnType, expected, template, bindings);
        }

        var paramOffset = 0;
        if (receiverType is not null && template.Parameters.Count > 0)
        {
            MatchGenericType(template.Parameters[0].Type, receiverType, template, bindings);
            paramOffset = 1;
        }

        for (var i = 0; i < call.Arguments.Count && i + paramOffset < template.Parameters.Count; i++)
        {
            BloodType? argumentExpected = null;
            try
            {
                argumentExpected = ResolveType(template.Parameters[i + paramOffset].Type, template.Namespace, bindings);
            }
            catch (InvalidOperationException)
            {
            }

            var pattern = template.Parameters[i + paramOffset].Type;
            var actual = InferExpr(call.Arguments[i], context, argumentExpected);
            if (argumentExpected is { IsNumeric: true } && actual.IsNumeric && bindings.ContainsKey(pattern.Name))
            {
                continue;
            }
            MatchGenericType(pattern, actual, template, bindings);
        }

        var missing = template.TypeParameters.Where(p => !bindings.ContainsKey(p)).ToList();
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"cannot infer type parameter(s) {string.Join(", ", missing)} for generic function `{template.Name}`");
        }

        return bindings;
    }

    private void MatchGenericType(
        TypeNode pattern,
        BloodType actual,
        FunctionDecl template,
        Dictionary<string, TypeNode> bindings)
    {
        if (pattern.IsFunctionType && actual.Kind == BloodTypeKind.Function)
        {
            var args = actual.Args;
            for (var i = 0; i < pattern.FunctionParameters.Count && i + 1 < args.Count; i++)
            {
                MatchGenericType(pattern.FunctionParameters[i], args[i], template, bindings);
            }

            if (pattern.FunctionReturnType is not null && args.Count > 0)
            {
                MatchGenericType(pattern.FunctionReturnType, args[^1], template, bindings);
            }

            return;
        }

        if (pattern.TupleItems.Count > 0 && actual.ClrType is { IsGenericType: true }
            && actual.ClrType.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true)
        {
            var actualItems = actual.Args.Count > 0
                ? actual.Args
                : FlattenTupleClrTypes(actual.ClrType)
                    .Select(TypeSystem.FromClrType)
                    .ToList();
            for (var i = 0; i < pattern.TupleItems.Count && i < actualItems.Count; i++)
            {
                MatchGenericType(pattern.TupleItems[i], actualItems[i], template, bindings);
            }

            return;
        }

        if (pattern.IsSlice && pattern.ElementType is not null && actual.ClrType == typeof(ByteSlice))
        {
            MatchGenericType(pattern.ElementType, BloodType.U8, template, bindings);
            return;
        }

        if (pattern.ElementType is not null && actual.Kind == BloodTypeKind.Array && actual.Element is not null)
        {
            MatchGenericType(pattern.ElementType, actual.Element, template, bindings);
            return;
        }

        if (!pattern.IsFunctionType
            && !pattern.IsConstantArgument
            && pattern.ElementType is null
            && pattern.TupleItems.Count == 0
            && pattern.TypeArguments.Count == 0
            && template.TypeParameters.Contains(pattern.Name, StringComparer.Ordinal))
        {
            var canonical = CanonicalTypeNode(actual, template.Namespace);
            if (bindings.TryGetValue(pattern.Name, out var existing))
            {
                if (!TypeNodesEquivalent(existing, canonical))
                {
                    throw new InvalidOperationException(
                        $"conflicting inferred types for `{pattern.Name}` in `{template.Name}`: "
                        + $"`{TypeNodeKey(existing)}` and `{TypeNodeKey(canonical)}`");
                }
            }
            else
            {
                bindings[pattern.Name] = canonical;
            }

            return;
        }

        if (pattern.Name is "Vec" or "std.Vec" && actual.Kind == BloodTypeKind.Vec && actual.Args.Count == 1 && pattern.TypeArguments.Count == 1)
        {
            MatchGenericType(pattern.TypeArguments[0], actual.Args[0], template, bindings);
            return;
        }

        if (pattern.Name is "Option" or "std.Option" && actual.Kind == BloodTypeKind.Option && actual.Args.Count == 1 && pattern.TypeArguments.Count == 1)
        {
            MatchGenericType(pattern.TypeArguments[0], actual.Args[0], template, bindings);
            return;
        }

        if (pattern.Name is "Result" or "std.Result" && actual.Kind == BloodTypeKind.Result && actual.Args.Count == 2 && pattern.TypeArguments.Count == 2)
        {
            MatchGenericType(pattern.TypeArguments[0], actual.Args[0], template, bindings);
            MatchGenericType(pattern.TypeArguments[1], actual.Args[1], template, bindings);
            return;
        }

        if (pattern.TypeArguments.Count > 0 && actual.Args.Count == pattern.TypeArguments.Count)
        {
            for (var i = 0; i < pattern.TypeArguments.Count; i++)
            {
                MatchGenericType(pattern.TypeArguments[i], actual.Args[i], template, bindings);
            }
        }
    }

    private FunctionInfo SpecializeGenericFunction(FunctionDecl template, Dictionary<string, TypeNode> bindings)
    {
        var templateKey = ComposeDeclKey(template.Namespace, template.Name);
        var instanceKey = templateKey + "<"
            + string.Join(",", template.TypeParameters.Select(p => TypeNodeKey(bindings[p])))
            + ">";
        if (_genericFunctionInstances.TryGetValue(instanceKey, out var existing))
        {
            return existing;
        }

        var specName = template.Name + "__spec" + _genericFunctionCounter++;
        var specDecl = template with
        {
            Name = specName,
            TypeParameters = [],
            Parameters = template.Parameters
                .Select(p => p with { Type = SubstituteTypeNode(p.Type, bindings) })
                .ToList(),
            ReturnType = template.ReturnType is null ? null : SubstituteTypeNode(template.ReturnType, bindings),
        };

        var host = GetOrCreateNamespaceHost(template.Namespace);
        var returnType = ResolveType(specDecl.ReturnType, template.Namespace, bindings);
        var parameterTypes = specDecl.Parameters
            .Select(p => ResolveType(p.Type, template.Namespace, bindings))
            .ToList();
        var methodName = specDecl.Name.Replace('.', '_');
        var method = new MethodDefinition(
            methodName,
            MethodAttributes.Static | MethodAttributes.HideBySig
                | (template.IsPublic ? MethodAttributes.Public : MethodAttributes.Assembly),
            TypeRef(returnType));
        for (var i = 0; i < specDecl.Parameters.Count; i++)
        {
            method.Parameters.Add(new ParameterDefinition(
                specDecl.Parameters[i].Name,
                ParameterAttributes.None,
                ParameterStorageTypeRef(parameterTypes[i], specDecl.Parameters[i].IsMut)));
        }

        host.Methods.Add(method);
        var info = new FunctionInfo
        {
            Decl = specDecl,
            ReturnType = returnType,
            ParameterTypes = parameterTypes,
            Method = method,
            HostType = host,
            TypeBindings = bindings,
        };
        _functions[info.Key] = info;
        _genericFunctionInstances[instanceKey] = info;
        return info;
    }

    private TypeNode SubstituteTypeNode(TypeNode node, IReadOnlyDictionary<string, TypeNode> bindings)
    {
        if (!node.IsFunctionType
            && !node.IsConstantArgument
            && node.ElementType is null
            && node.TupleItems.Count == 0
            && node.TypeArguments.Count == 0
            && bindings.TryGetValue(node.Name, out var replacement))
        {
            return replacement;
        }

        return new TypeNode
        {
            Name = node.Name,
            IsConstantArgument = node.IsConstantArgument,
            IsFunctionType = node.IsFunctionType,
            FunctionParameters = node.FunctionParameters.Select(p => SubstituteTypeNode(p, bindings)).ToList(),
            FunctionReturnType = node.FunctionReturnType is null ? null : SubstituteTypeNode(node.FunctionReturnType, bindings),
            TypeArguments = node.TypeArguments.Select(a => SubstituteTypeNode(a, bindings)).ToList(),
            ElementType = node.ElementType is null ? null : SubstituteTypeNode(node.ElementType, bindings),
            ArrayLength = node.ArrayLength,
            IsSlice = node.IsSlice,
            TupleItems = node.TupleItems.Select(t => SubstituteTypeNode(t, bindings)).ToList(),
            IsUnit = node.IsUnit,
        };
    }

    private TypeNode CanonicalTypeNode(BloodType type, string currentNamespace)
    {
        if (type.Kind == BloodTypeKind.Function)
        {
            var args = type.Args;
            return new TypeNode
            {
                IsFunctionType = true,
                FunctionParameters = args.Take(Math.Max(0, args.Count - 1))
                    .Select(a => CanonicalTypeNode(a, currentNamespace)).ToList(),
                FunctionReturnType = args.Count == 0
                    ? new TypeNode { IsUnit = true }
                    : CanonicalTypeNode(args[^1], currentNamespace),
            };
        }

        if (type.Kind == BloodTypeKind.Vec)
        {
            return TypeNode.Named("Vec", [CanonicalTypeNode(type.Args[0], currentNamespace)]);
        }

        if (type.Kind == BloodTypeKind.Option)
        {
            return TypeNode.Named("Option", [CanonicalTypeNode(type.Args[0], currentNamespace)]);
        }

        if (type.Kind == BloodTypeKind.Result)
        {
            return TypeNode.Named("Result", [
                CanonicalTypeNode(type.Args[0], currentNamespace),
                CanonicalTypeNode(type.Args[1], currentNamespace),
            ]);
        }

        if (type.ClrType == typeof(ByteSlice))
        {
            return new TypeNode { ElementType = TypeNode.Named("u8"), IsSlice = true };
        }

        if (type.Kind == BloodTypeKind.Array && type.Element is not null)
        {
            return new TypeNode
            {
                ElementType = CanonicalTypeNode(type.Element, currentNamespace),
                ArrayLength = type.ArrayLength,
                IsSlice = type.ArrayLength is null,
            };
        }

        if (type.ClrType is { IsGenericType: true }
            && type.ClrType.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true)
        {
            var items = type.Args.Count > 0
                ? type.Args
                : FlattenTupleClrTypes(type.ClrType)
                    .Select(TypeSystem.FromClrType)
                    .ToList();
            return new TypeNode
            {
                TupleItems = items
                    .Select(a => CanonicalTypeNode(a, currentNamespace)).ToList(),
            };
        }

        if (type.Kind == BloodTypeKind.Dotnet && type.ClrType is { IsGenericType: true } clr)
        {
            var defName = clr.GetGenericTypeDefinition().FullName!;
            var tick = defName.IndexOf('`');
            if (tick >= 0)
            {
                defName = defName[..tick];
            }

            return TypeNode.Named(defName, clr.GetGenericArguments()
                .Select(a => CanonicalTypeNode(TypeSystem.FromClrType(a), currentNamespace)).ToList());
        }

        if (type.Kind == BloodTypeKind.Dotnet && type.ClrType is not null)
        {
            return TypeNode.Named(type.ClrType.FullName ?? type.ClrType.Name);
        }

        return TypeNode.Named(type.Kind == BloodTypeKind.Any ? "System.Object" : type.Name);
    }

    private bool TryResolveGenericUserType(
        string name,
        List<TypeNode> typeArguments,
        string currentNamespace,
        IReadOnlyDictionary<string, TypeNode>? inheritedBindings,
        out BloodType result)
    {
        result = BloodType.Any;
        if (!TryFindGenericType(name, currentNamespace, out var templateKey, out var structTemplate, out var enumTemplate))
        {
            return false;
        }

        var typeParameters = structTemplate?.TypeParameters ?? enumTemplate!.TypeParameters;
        if (typeArguments.Count != typeParameters.Count)
        {
            throw new InvalidOperationException(
                $"generic type `{templateKey}` expects {typeParameters.Count} type argument(s), got {typeArguments.Count}");
        }

        var resolvedArgs = typeArguments
            .Select(a => ResolveType(a, currentNamespace, inheritedBindings))
            .ToList();
        var canonicalArgs = resolvedArgs
            .Select(a => CanonicalTypeNode(a, structTemplate?.Namespace ?? enumTemplate!.Namespace))
            .ToList();
        var instanceKey = templateKey + "<" + string.Join(",", canonicalArgs.Select(TypeNodeKey)) + ">";
        if (!_genericTypeInstances.TryGetValue(instanceKey, out var info))
        {
            var bindings = new Dictionary<string, TypeNode>(StringComparer.Ordinal);
            for (var i = 0; i < typeParameters.Count; i++)
            {
                bindings[typeParameters[i]] = canonicalArgs[i];
            }

            var specName = templateKey.Split('.').Last() + "__g" + _genericTypeCounter++;
            if (structTemplate is not null)
            {
                var spec = structTemplate with
                {
                    Name = specName,
                    TypeParameters = [],
                    Fields = structTemplate.Fields
                        .Select(f => f with { Type = SubstituteTypeNode(f.Type, bindings), DefaultValue = f.DefaultValue })
                        .ToList(),
                };
                info = new BloodTypeInfo
                {
                    FullName = ComposeDeclKey(structTemplate.Namespace, specName),
                    TemplateFullName = templateKey,
                    Definition = null!,
                    Struct = spec,
                };
            }
            else
            {
                var spec = enumTemplate! with
                {
                    Name = specName,
                    TypeParameters = [],
                    Variants = enumTemplate.Variants
                        .Select(v => v with
                        {
                            Fields = v.Fields
                                .Select(f => f with { Type = SubstituteTypeNode(f.Type, bindings) })
                                .ToList(),
                        })
                        .ToList(),
                };
                info = new BloodTypeInfo
                {
                    FullName = ComposeDeclKey(enumTemplate.Namespace, specName),
                    TemplateFullName = templateKey,
                    Definition = null!,
                    Enum = spec,
                    IsSimpleEnum = spec.Variants.All(v => v.Fields.Count == 0),
                };
            }

            _types[info.FullName] = info;
            _genericTypeInstances[instanceKey] = info;
            EnsureTypeSkeleton(info);
            EmitTypeInitializer(info);
        }

        result = new BloodType(
            BloodTypeKind.User,
            info.FullName,
            resolvedArgs,
            ClrType: null);
        return true;
    }

    private bool TryFindGenericType(
        string name,
        string currentNamespace,
        out string templateKey,
        out StructDecl? structTemplate,
        out EnumDecl? enumTemplate)
    {
        var normalized = name.StartsWith("dotnet.", StringComparison.Ordinal) ? name["dotnet.".Length..] : name;
        if (_genericStructs.TryGetValue(normalized, out structTemplate!))
        {
            templateKey = normalized;
            enumTemplate = null;
            return true;
        }

        if (_genericEnums.TryGetValue(normalized, out enumTemplate!))
        {
            templateKey = normalized;
            structTemplate = null;
            return true;
        }

        var qualified = ComposeKey(currentNamespace, normalized);
        if (_genericStructs.TryGetValue(qualified, out structTemplate!))
        {
            templateKey = qualified;
            enumTemplate = null;
            return true;
        }

        if (_genericEnums.TryGetValue(qualified, out enumTemplate!))
        {
            templateKey = qualified;
            structTemplate = null;
            return true;
        }

        var suffix = "." + normalized;
        var structMatches = _genericStructs
            .Where(pair => pair.Key.EndsWith(suffix, StringComparison.Ordinal))
            .ToList();
        var enumMatches = _genericEnums
            .Where(pair => pair.Key.EndsWith(suffix, StringComparison.Ordinal))
            .ToList();
        var total = structMatches.Count + enumMatches.Count;
        if (total == 1)
        {
            if (structMatches.Count == 1)
            {
                templateKey = structMatches[0].Key;
                structTemplate = structMatches[0].Value;
                enumTemplate = null;
            }
            else
            {
                templateKey = enumMatches[0].Key;
                structTemplate = null;
                enumTemplate = enumMatches[0].Value;
            }

            return true;
        }

        templateKey = "";
        structTemplate = null;
        enumTemplate = null;
        return false;
    }

    private static bool TypeNodesEquivalent(TypeNode left, TypeNode right) => TypeNodeKey(left) == TypeNodeKey(right);

    private static string TypeNodeKey(TypeNode node)
    {
        if (node.IsUnit) return "()";
        if (node.IsFunctionType)
        {
            return "fn(" + string.Join(",", node.FunctionParameters.Select(TypeNodeKey)) + ")->"
                + TypeNodeKey(node.FunctionReturnType ?? new TypeNode { IsUnit = true });
        }

        if (node.ElementType is not null)
        {
            return "[" + TypeNodeKey(node.ElementType) + (node.ArrayLength is null ? "" : ";" + node.ArrayLength) + "]";
        }

        if (node.TupleItems.Count > 0)
        {
            return "(" + string.Join(",", node.TupleItems.Select(TypeNodeKey)) + ")";
        }

        return node.Name + (node.TypeArguments.Count == 0
            ? ""
            : "<" + string.Join(",", node.TypeArguments.Select(TypeNodeKey)) + ">");
    }
}
