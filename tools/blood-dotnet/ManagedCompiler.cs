using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Text;
using Blood.Runtime;
using Mono.Cecil;
using Mono.Cecil.Cil;
using FieldAttributes = Mono.Cecil.FieldAttributes;
using MethodAttributes = Mono.Cecil.MethodAttributes;
using MethodBody = Mono.Cecil.Cil.MethodBody;
using ParameterAttributes = Mono.Cecil.ParameterAttributes;
using TypeAttributes = Mono.Cecil.TypeAttributes;

namespace Blood.Dotnet;

internal sealed record ManagedCompileOptions(
    string AssemblyName,
    string OutputPath,
    IReadOnlyList<string> References,
    bool TestRunner = false,
    string? TestFilter = null);

internal sealed record ManagedCompileResult(
    string OutputPath,
    bool HasEntryPoint,
    int FunctionCount,
    int TypeCount);

internal sealed class FunctionInfo
{
    public required FunctionDecl Decl { get; init; }
    public required BloodType ReturnType { get; init; }
    public required List<BloodType> ParameterTypes { get; init; }
    public required MethodDefinition Method { get; init; }
    public required TypeDefinition HostType { get; init; }
    public bool IsMain { get; init; }
    public IReadOnlyDictionary<string, TypeNode>? TypeBindings { get; init; }
    public string Key => ManagedCompiler.ComposeDeclKey(Decl.Namespace, Decl.Name);
}

internal sealed class BloodFieldInfo
{
    public required FieldNode Node { get; init; }
    public required BloodType Type { get; init; }
    public required FieldDefinition Definition { get; init; }
}

internal sealed class VariantInfo
{
    public required VariantNode Node { get; init; }
    public required int Tag { get; init; }
    public required Dictionary<string, BloodFieldInfo> Fields { get; init; }
    public MethodDefinition? Factory { get; set; }
}

internal sealed class BloodTypeInfo
{
    public required string FullName { get; init; }
    public string? TemplateFullName { get; init; }
    public required TypeDefinition Definition { get; set; }
    public StructDecl? Struct { get; init; }
    public EnumDecl? Enum { get; init; }
    public bool IsSimpleEnum { get; init; }
    public bool SkeletonPopulated { get; set; }
    public Dictionary<string, BloodFieldInfo> Fields { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, VariantInfo> Variants { get; } = new(StringComparer.Ordinal);
    public MethodDefinition? Constructor { get; set; }
}

internal sealed record LoopBindingInfo(VariableDefinition Local, BloodType Type);

internal sealed record CaptureCellInfo(VariableDefinition BoxLocal, BloodType Type, FieldReference ValueField);

internal sealed record DotnetMemberStep(MemberInfo Member, bool IsStatic, Type ReceiverType, Type MemberType);

internal sealed class LoopContext
{
    public required Instruction BreakTarget { get; init; }
    public required Instruction ContinueTarget { get; init; }
    public int ExceptionDepth { get; init; }
    public IReadOnlyList<LoopBindingInfo>? Bindings { get; init; }
    public VariableDefinition? ResultLocal { get; init; }
    public BloodType? ResultType { get; init; }
}

internal sealed class MethodContext
{
    public required FunctionInfo Function { get; init; }
    public required MethodDefinition Method { get; set; }
    public required ILProcessor IL { get; set; }
    public Dictionary<string, VariableDefinition> Locals { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, BloodType> Variables { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, int> Parameters { get; } = new(StringComparer.Ordinal);
    public HashSet<string> MutableStringLocals { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, CaptureCellInfo> CaptureCells { get; } = new(StringComparer.Ordinal);
    public Stack<LoopContext> Loops { get; } = new();
    public int TempCounter { get; set; }
    public int ExceptionDepth { get; set; }
    public int FinallyDepth { get; set; }
    public VariableDefinition? ReturnLocal { get; set; }
    public Instruction? ReturnEpilogue { get; set; }
    public VariableDefinition? ActiveExceptionLocal { get; set; }
    public string Namespace => Function.Decl.Namespace;
}

internal sealed partial class ManagedCompiler
{
    private readonly ProgramNode _program;
    private readonly ManagedCompileOptions _options;
    private readonly DotnetResolver _resolver;
    private readonly AssemblyDefinition _assembly;
    private readonly ModuleDefinition _module;
    private readonly Dictionary<string, FunctionInfo> _functions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FunctionDecl> _genericFunctions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FunctionInfo> _genericFunctionInstances = new(StringComparer.Ordinal);
    private readonly HashSet<string> _emittedFunctionKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StructDecl> _genericStructs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, EnumDecl> _genericEnums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BloodTypeInfo> _genericTypeInstances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BloodTypeInfo> _types = new(StringComparer.Ordinal);
    private readonly HashSet<string> _initializedTypeKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ConstDecl> _consts = new(StringComparer.Ordinal);
    private readonly List<ImplDecl> _implDecls = [];
    private sealed record TraitMethod(TypeNode Target, string? ConcreteKey, FunctionDecl Method);
    private readonly Dictionary<string, List<TraitMethod>> _traitImpls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeDefinition> _namespaceHosts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TypeDefinition> _userTypeDefinitions = new(StringComparer.Ordinal);
    private FunctionInfo? _main;

    public ManagedCompiler(
        ProgramNode program,
        ManagedCompileOptions options,
        DotnetResolver? resolver = null)
    {
        _program = program;
        _options = options;
        _resolver = resolver ?? new DotnetResolver(options.References);
        _assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(options.AssemblyName, new Version(1, 0, 0, 0)),
            options.AssemblyName + ".dll",
            new ModuleParameters
            {
                Kind = ModuleKind.Dll,
                ReflectionImporterProvider = new FrameworkImporterProvider(),
            });
        _module = _assembly.MainModule;
    }

    public ManagedCompileResult Compile()
    {
        CollectDeclarations(_program.Items, "");
        EnsureBuiltinErrorTypes();
        RegisterTraitImpls();
        CollectStandardFunctions();
        ValidateDeclarations();
        if (_options.TestRunner || _main is not null)
        {
            RestrictToReachableFunctions();
        }

        CreateTypeSkeletons();
        CreateFunctions();
        EmitTypeInitializers();
        EmitFunctionBodies();

        if (_options.TestRunner)
        {
            EmitTestRunner();
        }
        else if (_main is not null)
        {
            _module.EntryPoint = _main.Method;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(_options.OutputPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _assembly.Write(_options.OutputPath);
        EnsureMinimumStackSize(_options.OutputPath, 256);
        return new ManagedCompileResult(
            _options.OutputPath,
            _options.TestRunner || _main is not null,
            _functions.Count,
            _types.Count);
    }

    private static void EnsureMinimumStackSize(string outputPath, ushort minimum)
    {
        var bodyOffsets = new List<int>();
        using (var stream = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var pe = new PEReader(stream))
        {
            var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            foreach (var handle in reader.MethodDefinitions)
            {
                var method = reader.GetMethodDefinition(handle);
                if (method.RelativeVirtualAddress == 0)
                {
                    continue;
                }

                var rva = method.RelativeVirtualAddress;
                foreach (var section in pe.PEHeaders.SectionHeaders)
                {
                    var reach = Math.Max(section.VirtualSize, section.SizeOfRawData);
                    if (rva < section.VirtualAddress || rva >= section.VirtualAddress + reach)
                    {
                        continue;
                    }

                    bodyOffsets.Add(section.PointerToRawData + rva - section.VirtualAddress);
                    break;
                }
            }
        }

        using var writable = new FileStream(outputPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        Span<byte> header = stackalloc byte[4];
        foreach (var offset in bodyOffsets)
        {
            writable.Position = offset;
            writable.ReadExactly(header);
            if ((header[0] & 0x3) != 0x3)
            {
                continue;
            }

            var current = BinaryPrimitives.ReadUInt16LittleEndian(header[2..]);
            if (current >= minimum)
            {
                continue;
            }

            BinaryPrimitives.WriteUInt16LittleEndian(header[2..], minimum);
            writable.Position = offset + 2;
            writable.Write(header[2..]);
        }
    }

    private void EmitTestRunner()
    {
        var runner = new TypeDefinition(
            "Blood.Generated",
            "__TestRunner",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _module.TypeSystem.Object);
        _module.Types.Add(runner);
        var main = new MethodDefinition(
            "Main",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            _module.TypeSystem.Int32);
        var body = new MethodBody(main) { InitLocals = true };
        main.Body = body;
        var il = body.GetILProcessor();
        var failures = new VariableDefinition(_module.TypeSystem.Int32);
        var exceptionLocal = new VariableDefinition(_module.ImportReference(typeof(Exception)));
        body.Variables.Add(failures);
        body.Variables.Add(exceptionLocal);
        var writeLine = _module.ImportReference(
            typeof(Console).GetMethod(nameof(Console.WriteLine), [typeof(string)])!);
        var exceptionText = _module.ImportReference(
            typeof(Exception).GetMethod(nameof(Exception.ToString), Type.EmptyTypes)!);
        var stringConcat = _module.ImportReference(
            typeof(string).GetMethod(nameof(string.Concat), [typeof(string), typeof(string)])!);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc, failures);
        foreach (var fn in _functions.Values
                     .Where(f => f.Decl.IsTest)
                     .OrderBy(f => f.Decl.TestName, StringComparer.Ordinal)
                     .ThenBy(f => f.Decl.Name, StringComparer.Ordinal))
        {
            var label = fn.Decl.TestName ?? fn.Decl.Name;
            il.Emit(OpCodes.Ldstr, $"test: {label}");
            il.Emit(OpCodes.Call, writeLine);
            il.BeginExceptionBlock();
            il.Emit(OpCodes.Call, fn.Method);
            if (fn.ReturnType.Kind != BloodTypeKind.Unit)
            {
                il.Emit(OpCodes.Pop);
            }

            il.Emit(OpCodes.Ldstr, "  ok");
            il.Emit(OpCodes.Call, writeLine);
            il.BeginCatchBlock(_module.ImportReference(typeof(Exception)));
            il.Emit(OpCodes.Stloc, exceptionLocal);
            il.Emit(OpCodes.Ldstr, "  FAIL: ");
            il.Emit(OpCodes.Ldloc, exceptionLocal);
            il.Emit(OpCodes.Callvirt, exceptionText);
            il.Emit(OpCodes.Call, stringConcat);
            il.Emit(OpCodes.Call, writeLine);
            il.Emit(OpCodes.Ldloc, failures);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Add);
            il.Emit(OpCodes.Stloc, failures);
            il.EndExceptionBlock();
        }

        il.Emit(OpCodes.Ldloc, failures);
        il.Emit(OpCodes.Ret);
        runner.Methods.Add(main);
        _module.EntryPoint = main;
    }

    private void CollectDeclarations(IEnumerable<TopLevel> items, string inheritedNamespace)
    {
        foreach (var item in items)
        {
            switch (item)
            {
                case NamespaceDecl ns:
                    var combined = CombineNamespace(inheritedNamespace, ns.Name);
                    if (ns.Items is null)
                    {
                        throw new InvalidOperationException("namespace block has no items");
                    }

                    CollectDeclarations(ns.Items, combined);
                    break;
                case FunctionDecl fn:
                    var normalized = NormalizeNamespace(inheritedNamespace, fn.Namespace);
                    var fixedFn = fn with { Namespace = normalized };
                    var key = ComposeDeclKey(normalized, fixedFn.Name);
                    if (fixedFn.TypeParameters.Count > 0)
                    {
                        if (!_genericFunctions.TryAdd(key, fixedFn))
                        {
                            throw new InvalidOperationException($"duplicate Blood function `{key}`");
                        }

                        break;
                    }

                    if (!_functions.TryAdd(key, new FunctionInfo
                    {
                        Decl = fixedFn,
                        ReturnType = BloodType.Unit,
                        ParameterTypes = [],
                        Method = null!,
                        HostType = null!,
                        IsMain = fixedFn.Name == "main",
                    }))
                    {
                        throw new InvalidOperationException($"duplicate Blood function `{key}`");
                    }

                    break;
                case StructDecl st:
                    var structNs = NormalizeNamespace(inheritedNamespace, st.Namespace);
                    var fixedStruct = st with { Namespace = structNs };
                    var structKey = ComposeDeclKey(structNs, fixedStruct.Name);
                    if (fixedStruct.TypeParameters.Count > 0)
                    {
                        if (!_genericStructs.TryAdd(structKey, fixedStruct))
                        {
                            throw new InvalidOperationException($"duplicate Blood type `{structKey}`");
                        }

                        break;
                    }

                    if (_types.ContainsKey(structKey) || _functions.ContainsKey(structKey))
                    {
                        throw new InvalidOperationException($"duplicate Blood name `{structKey}`");
                    }

                    _types.Add(structKey, new BloodTypeInfo
                    {
                        FullName = structKey,
                        Definition = null!,
                        Struct = fixedStruct,
                    });
                    break;
                case EnumDecl en:
                    var enumNs = NormalizeNamespace(inheritedNamespace, en.Namespace);
                    var fixedEnum = en with { Namespace = enumNs };
                    var enumKey = ComposeDeclKey(enumNs, fixedEnum.Name);
                    if (fixedEnum.TypeParameters.Count > 0)
                    {
                        if (!_genericEnums.TryAdd(enumKey, fixedEnum))
                        {
                            throw new InvalidOperationException($"duplicate Blood type `{enumKey}`");
                        }

                        break;
                    }

                    if (_types.ContainsKey(enumKey) || _functions.ContainsKey(enumKey))
                    {
                        throw new InvalidOperationException($"duplicate Blood name `{enumKey}`");
                    }

                    _types.Add(enumKey, new BloodTypeInfo
                    {
                        FullName = enumKey,
                        Definition = null!,
                        Enum = fixedEnum,
                        IsSimpleEnum = fixedEnum.Variants.All(v => v.Fields.Count == 0),
                    });
                    break;
                case ConstDecl c:
                    var constNs = NormalizeNamespace(inheritedNamespace, c.Namespace);
                    var constKey = ComposeDeclKey(constNs, c.Name);
                    if (!_consts.TryAdd(constKey, c with { Namespace = constNs }))
                    {
                        throw new InvalidOperationException($"duplicate Blood constant `{constKey}`");
                    }

                    break;
                case ImplDecl impl:
                    var implNs = NormalizeNamespace(inheritedNamespace, impl.Namespace);
                    _implDecls.Add(impl with
                    {
                        Namespace = implNs,
                        Methods = impl.Methods.Select(m => m with { Namespace = implNs }).ToList(),
                    });
                    break;
            }
        }
    }

    private void EnsureBuiltinErrorTypes()
    {
        AddBuiltinStruct("Overflow", []);
        AddBuiltinStruct("NotFound", []);
        AddBuiltinStruct("DivByZero", []);
        AddBuiltinStruct("Malformed", [new FieldNode("at", TypeNode.Named("u64"), IsPublic: true)]);
    }

    private void AddBuiltinStruct(string name, List<FieldNode> fields)
    {
        var fullName = "std." + name;
        if (_types.ContainsKey(fullName) || _functions.ContainsKey(fullName))
        {
            return;
        }

        _types.Add(fullName, new BloodTypeInfo
        {
            FullName = fullName,
            Definition = null!,
            Struct = new StructDecl("std", name, true, [], [], fields),
        });
    }

    private void RegisterTraitImpls()
    {
        foreach (var impl in _implDecls)
        {
            var concreteKey = impl.TypeParameters.Count == 0
                ? TraitTargetKey(ResolveType(impl.TargetType, impl.Namespace))
                : null;
            var targetKey = concreteKey ?? TypeNodeKey(impl.TargetType);
            var traitName = NormalizeTraitName(impl.TraitName, impl.Namespace);
            foreach (var method in impl.Methods)
            {
                var fixedMethod = SubstituteSelfType(method, impl.TargetType);
                var syntheticName = $"__impl_{SanitizeTraitPart(traitName)}_{SanitizeTraitPart(targetKey)}_{method.Name}";
                var fixedDecl = fixedMethod with
                {
                    Namespace = impl.Namespace,
                    Name = syntheticName,
                    TypeParameters = [.. impl.TypeParameters, .. method.TypeParameters],
                    IsPublic = true,
                };
                var name = ComposeKey(traitName, method.Name);
                if (!_traitImpls.TryGetValue(name, out var candidates))
                {
                    _traitImpls.Add(name, candidates = []);
                }
                if (candidates.Any(c => c.Method.Name == syntheticName))
                {
                    throw new InvalidOperationException($"duplicate trait impl method `{name} for {targetKey}`");
                }
                candidates.Add(new TraitMethod(impl.TargetType, concreteKey, fixedDecl));
                if (fixedDecl.TypeParameters.Count > 0)
                {
                    continue;
                }
                var functionKey = ComposeDeclKey(impl.Namespace, syntheticName);
                if (!_functions.TryAdd(functionKey, new FunctionInfo
                {
                    Decl = fixedDecl,
                    ReturnType = BloodType.Unit,
                    ParameterTypes = [],
                    Method = null!,
                    HostType = null!,
                }))
                {
                    throw new InvalidOperationException(
                        $"duplicate trait impl method `{traitName} for {targetKey}.{method.Name}`");
                }

            }
        }
    }

    private static FunctionDecl SubstituteSelfType(FunctionDecl method, TypeNode targetType)
    {
        return method with
        {
            Parameters = method.Parameters
                .Select(p => p with { Type = ReplaceSelfType(p.Type, targetType) })
                .ToList(),
            ReturnType = method.ReturnType is null
                ? null
                : ReplaceSelfType(method.ReturnType, targetType),
        };
    }

    private static TypeNode ReplaceSelfType(TypeNode node, TypeNode targetType)
    {
        if (node.Name == "Self" && node.ElementType is null && !node.IsFunctionType && node.TupleItems.Count == 0)
        {
            return targetType;
        }

        return new TypeNode
        {
            Name = node.Name,
            TypeArguments = node.TypeArguments.Select(t => ReplaceSelfType(t, targetType)).ToList(),
            IsConstantArgument = node.IsConstantArgument,
            FunctionParameters = node.FunctionParameters.Select(t => ReplaceSelfType(t, targetType)).ToList(),
            FunctionReturnType = node.FunctionReturnType is null
                ? null
                : ReplaceSelfType(node.FunctionReturnType, targetType),
            IsFunctionType = node.IsFunctionType,
            ElementType = node.ElementType is null ? null : ReplaceSelfType(node.ElementType, targetType),
            ArrayLength = node.ArrayLength,
            IsSlice = node.IsSlice,
            TupleItems = node.TupleItems.Select(t => ReplaceSelfType(t, targetType)).ToList(),
            IsUnit = node.IsUnit,
        };
    }

    private static string NormalizeTraitName(string traitName, string currentNamespace)
    {
        return traitName.StartsWith("std.", StringComparison.Ordinal)
            || traitName.StartsWith("core.", StringComparison.Ordinal)
            ? traitName
            : NormalizeNamespace(currentNamespace, traitName);
    }

    private static string SanitizeTraitPart(string value) =>
        string.Concat(value.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_'));

    private static string TraitTargetKey(BloodType type)
    {
        if (type.Kind == BloodTypeKind.Dotnet && type.ClrType is not null)
        {
            return "dotnet:" + (type.ClrType.FullName ?? type.ClrType.Name);
        }

        if (type.Kind is BloodTypeKind.Vec or BloodTypeKind.Option or BloodTypeKind.Result)
        {
            return type.Kind + "<" + string.Join(",", type.Args.Select(TraitTargetKey)) + ">";
        }

        return type.Name;
    }

    private void ValidateDeclarations()
    {
        foreach (var type in _types.Values)
        {
            var typeParameters = type.Struct?.TypeParameters ?? type.Enum?.TypeParameters ?? [];
            if (typeParameters.Count > 0)
            {
                throw new InvalidOperationException(
                    $"generic Blood type `{type.FullName}` is not supported by the managed backend yet");
            }
        }

        var mains = _functions.Values.Where(f => f.Decl.Name == "main").ToList();
        if (mains.Count > 1)
        {
            throw new InvalidOperationException("multiple Blood `main` functions are not supported");
        }

        _main = mains.FirstOrDefault();
    }

    private void CollectStandardFunctions()
    {
        var calls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in _functions.Values.Select(f => f.Decl).Concat(_genericFunctions.Values)
                     .Concat(_traitImpls.Values.SelectMany(methods => methods).Select(m => m.Method)))
        {
            if (function.Body is not null)
            {
                CollectCalledNames(function.Body, calls);
            }
        }

        var exp = calls.Any(name => name == "exp" || name.EndsWith(".exp", StringComparison.Ordinal));
        var exp2 = calls.Any(name => name == "exp2" || name.EndsWith(".exp2", StringComparison.Ordinal));
        if (exp || exp2)
        {
            var functions = new List<string> { "exp_kernel32" };
            if (exp) functions.AddRange(["std.f32.exp", "exp32_subnormal"]);
            if (exp2) functions.Add("std.f32.exp2");
            ImportStandardFunctions("std/math/exp.blood", functions);
        }

        if (calls.Contains("std.hash.mix64"))
        {
            ImportStandardFunctions("std/hash_fast.blood", ["std.hash.mix64"]);
        }
    }

    private void ImportStandardFunctions(string source, IReadOnlyList<string> names)
    {
        using var stream = typeof(ManagedCompiler).Assembly.GetManifestResourceStream(source)
            ?? throw new InvalidOperationException($"missing Blood source `{source}`");
        using var reader = new StreamReader(stream);
        var tokens = new Lexer(source, reader.ReadToEnd()).Lex();
        var items = new Parser(source, tokens, Parser.CollectDeclaredTypeNames(tokens)).ParseProgram().Items;
        var functions = items.OfType<FunctionDecl>().ToDictionary(f => f.Name, StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!functions.TryGetValue(name, out var function))
            {
                throw new InvalidOperationException($"missing Blood function `{name}` in `{source}`");
            }

            if (!_functions.ContainsKey(ComposeDeclKey(function.Namespace, name)))
            {
                CollectDeclarations([function with { IsPublic = false }], "");
            }
        }
    }

    private void RestrictToReachableFunctions()
    {
        var roots = new List<FunctionInfo>();
        if (_options.TestRunner)
        {
            roots.AddRange(_functions.Values.Where(f => f.Decl.IsTest
                && (string.IsNullOrEmpty(_options.TestFilter)
                    || (f.Decl.TestName ?? f.Decl.Name)
                        .Contains(_options.TestFilter, StringComparison.OrdinalIgnoreCase))));
        }
        else if (_main is not null)
        {
            roots.Add(_main);
        }
        else
        {
            return;
        }

        var reachable = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<FunctionDecl>();
        foreach (var root in roots.Select(f => f.Decl)
                     .Concat(_traitImpls.Values.SelectMany(methods => methods).Select(m => m.Method)))
        {
            if (reachable.Add(ComposeDeclKey(root.Namespace, root.Name)))
            {
                queue.Enqueue(root);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current.Body is null)
            {
                continue;
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            CollectCalledNames(current.Body, names);
            foreach (var name in names)
            {
                foreach (var target in ResolveCalledFunctions(name, current.Namespace))
                {
                    if (reachable.Add(ComposeDeclKey(target.Namespace, target.Name)))
                    {
                        queue.Enqueue(target);
                    }
                }
            }
        }

        foreach (var key in _functions.Keys.Where(key => !reachable.Contains(key)).ToList())
        {
            _functions.Remove(key);
        }
    }

    private IEnumerable<FunctionDecl> ResolveCalledFunctions(string name, string currentNamespace)
    {
        var qualified = ComposeKey(currentNamespace, name);
        var dot = name.LastIndexOf('.');
        var member = dot > 0 ? name[(dot + 1)..] : null;
        var suffix = "." + name;
        var memberSuffix = "." + member;
        foreach (var (key, decl) in _functions.Select(pair => (pair.Key, pair.Value.Decl))
                     .Concat(_genericFunctions.Select(pair => (pair.Key, pair.Value))))
        {
            if (key == name || key == qualified || key.EndsWith(suffix, StringComparison.Ordinal)
                || member is not null && (decl.Name == member || decl.Name.EndsWith(memberSuffix, StringComparison.Ordinal)))
            {
                yield return decl;
            }
        }
    }

    private void CollectCalledNames(BlockStmt block, HashSet<string> names)
    {
        foreach (var statement in block.Statements)
        {
            CollectCalledNames(statement, names);
        }
    }

    private void CollectCalledNames(Stmt statement, HashSet<string> names)
    {
        switch (statement)
        {
            case BlockStmt block:
                CollectCalledNames(block, names);
                break;
            case LetStmt let:
                CollectCalledNames(let.Value, names);
                break;
            case ExprStmt expr:
                CollectCalledNames(expr.Expression, names);
                break;
            case ReturnStmt { Value: not null } ret:
                CollectCalledNames(ret.Value, names);
                break;
            case BreakStmt { Value: not null } exit:
                CollectCalledNames(exit.Value, names);
                break;
            case ContinueStmt { Values: not null } next:
                foreach (var value in next.Values)
                {
                    CollectCalledNames(value, names);
                }

                break;
            case WhileStmt loop:
                CollectCalledNames(loop.Condition, names);
                CollectCalledNames(loop.Body, names);
                break;
            case LoopStmt loop:
                if (loop.Bindings is not null)
                {
                    foreach (var binding in loop.Bindings)
                    {
                        CollectCalledNames(binding.Init, names);
                    }
                }

                CollectCalledNames(loop.Body, names);
                break;
            case WhilePatternStmt loop:
                CollectCalledNames(loop.Value, names);
                CollectCalledNames(loop.Body, names);
                break;
            case LetPatternStmt letPattern:
                CollectCalledNames(letPattern.Value, names);
                CollectCalledNames(letPattern.ElseBlock, names);
                break;
            case ForStmt loop:
                CollectCalledNames(loop.Iterable, names);
                CollectCalledNames(loop.Body, names);
                break;
            case AssertStmt assert:
                CollectCalledNames(assert.Condition, names);
                break;
            case FailStmt fail:
                CollectCalledNames(fail.Value, names);
                break;
            case DeferStmt defer:
                CollectCalledNames(defer.Statement, names);
                break;
            case ProvideStmt provide:
                CollectCalledNames(provide.Body, names);
                break;
            case TryStmt tryStmt:
                CollectCalledNames(tryStmt.Body, names);
                foreach (var arm in tryStmt.CatchArms ?? [])
                {
                    CollectCalledNames(arm.Body, names);
                }

                if (tryStmt.CatchBlock is not null)
                {
                    CollectCalledNames(tryStmt.CatchBlock, names);
                }

                if (tryStmt.FinallyBlock is not null)
                {
                    CollectCalledNames(tryStmt.FinallyBlock, names);
                }

                break;
        }
    }

    private void CollectCalledNames(Expr expr, HashSet<string> names)
    {
        switch (expr)
        {
            case CallExpr call:
                if (call.Target is IdentifierExpr identifier)
                {
                    names.Add(identifier.Name);
                }
                else if (call.Target is MemberExpr member)
                {
                    names.Add(member.MemberName);
                    CollectCalledNames(member.Target, names);
                }
                else
                {
                    CollectCalledNames(call.Target, names);
                }

                foreach (var argument in call.Arguments)
                {
                    CollectCalledNames(argument, names);
                }

                break;
            case MemberExpr member:
                CollectCalledNames(member.Target, names);
                break;
            case BinaryExpr binary:
                CollectCalledNames(binary.Left, names);
                CollectCalledNames(binary.Right, names);
                break;
            case IsPatternExpr isPattern:
                CollectCalledNames(isPattern.Value, names);
                break;
            case AssertExpr assert:
                CollectCalledNames(assert.Condition, names);
                break;
            case UnaryExpr unary:
                CollectCalledNames(unary.Operand, names);
                break;
            case AssignExpr assign:
                CollectCalledNames(assign.Target, names);
                CollectCalledNames(assign.Value, names);
                break;
            case CastExpr cast:
                CollectCalledNames(cast.Value, names);
                break;
            case IndexExpr index:
                CollectCalledNames(index.Target, names);
                CollectCalledNames(index.Index, names);
                break;
            case ArrayExpr array:
                foreach (var element in array.Elements)
                {
                    CollectCalledNames(element, names);
                }

                if (array.RepeatCount is not null)
                {
                    CollectCalledNames(array.RepeatCount, names);
                }

                break;
            case TupleExpr tuple:
                foreach (var element in tuple.Elements)
                {
                    CollectCalledNames(element, names);
                }

                break;
            case StructLiteralExpr literal:
                foreach (var field in literal.Fields)
                {
                    CollectCalledNames(field.Value, names);
                }

                break;
            case BlockExpr block:
                CollectCalledNames(block.Block, names);
                break;
            case IfExpr ifExpr:
                CollectCalledNames(ifExpr.Condition, names);
                CollectCalledNames(ifExpr.Then, names);
                if (ifExpr.ElseBlock is not null)
                {
                    CollectCalledNames(ifExpr.ElseBlock, names);
                }

                if (ifExpr.ElseIf is not null)
                {
                    CollectCalledNames(ifExpr.ElseIf, names);
                }

                break;
            case MatchExpr match:
                CollectCalledNames(match.Value, names);
                foreach (var arm in match.Arms)
                {
                    if (arm.Guard is not null)
                    {
                        CollectCalledNames(arm.Guard, names);
                    }

                    CollectCalledNames(arm.Body, names);
                }

                break;
            case ProvideExpr provide:
                CollectCalledNames(provide.Body, names);
                break;
            case TryExpr tryExpr:
                CollectCalledNames(tryExpr.Body, names);
                if (tryExpr.CatchBlock is not null)
                {
                    CollectCalledNames(tryExpr.CatchBlock, names);
                }

                if (tryExpr.CatchArms is not null)
                {
                    foreach (var arm in tryExpr.CatchArms)
                    {
                        CollectCalledNames(arm.Body, names);
                    }
                }

                if (tryExpr.FinallyBlock is not null)
                {
                    CollectCalledNames(tryExpr.FinallyBlock, names);
                }

                break;
            case TryValueExpr tryValue:
                CollectCalledNames(tryValue.Value, names);
                break;
            case CatchExpr catchExpr:
                CollectCalledNames(catchExpr.Value, names);
                foreach (var arm in catchExpr.Arms)
                {
                    CollectCalledNames(arm.Body, names);
                }

                break;
            case ComprehensionExpr comprehension:
                CollectCalledNames(comprehension.Iterable, names);
                CollectCalledNames(comprehension.Element, names);
                if (comprehension.Filter is not null) CollectCalledNames(comprehension.Filter, names);
                break;
            case LoopExpr loop:
                if (loop.Bindings is not null)
                {
                    foreach (var binding in loop.Bindings)
                    {
                        CollectCalledNames(binding.Init, names);
                    }
                }

                CollectCalledNames(loop.Body, names);
                break;
            case ForExpr loop:
                names.Add(loop.Binding);
                CollectCalledNames(loop.Iterable, names);
                CollectCalledNames(loop.Body, names);
                if (loop.ElseBlock is not null)
                {
                    CollectCalledNames(loop.ElseBlock, names);
                }

                break;
            case TaggedStringExpr tagged:
                names.Add(tagged.Tag + ".begin");
                names.Add("lit");
                names.Add("val");
                names.Add("finish");
                foreach (var hole in ParseStringSegments(
                             tagged.Literal.RawText,
                             null,
                             tagged.Literal.IsRaw,
                             preserveEmptyLiterals: true).OfType<Expr>())
                {
                    CollectCalledNames(hole, names);
                }

                break;
            case PostfixExpr postfix:
                CollectCalledNames(postfix.Operand, names);
                break;
            case RangeExpr range:
                if (range.Start is not null) CollectCalledNames(range.Start, names);
                if (range.End is not null) CollectCalledNames(range.End, names);
                break;
            case ClosureExpr closure:
                CollectCalledNames(closure.Body, names);
                break;
            case IdentifierExpr identifierValue when !identifierValue.Name.StartsWith(".", StringComparison.Ordinal):
                names.Add(identifierValue.Name);
                break;
            case NamedArgExpr named:
                CollectCalledNames(named.Value, names);
                break;
            case ReturnExpr { Value: not null } ret:
                CollectCalledNames(ret.Value, names);
                break;
        }
    }

    private void CreateTypeSkeletons()
    {
        var index = 0;
        while (true)
        {
            while (index < _types.Count)
            {
                EnsureTypeDefinition(_types.Values.ElementAt(index++));
            }

            var pending = _types.Values.FirstOrDefault(type => !type.SkeletonPopulated);
            if (pending is null)
            {
                break;
            }

            PopulateTypeSkeleton(pending);
        }
    }

    private void EnsureTypeSkeleton(BloodTypeInfo info)
    {
        EnsureTypeDefinition(info);
        PopulateTypeSkeleton(info);
    }

    private void EnsureTypeDefinition(BloodTypeInfo info)
    {
        if (info.Definition is not null)
        {
            return;
        }

        if (info.Struct is not null || info.Enum is { } && !info.IsSimpleEnum)
        {
            var definition = new TypeDefinition(
                info.Struct?.Namespace ?? info.Enum!.Namespace,
                info.Struct?.Name ?? info.Enum!.Name,
                TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                _module.TypeSystem.Object);
            _module.Types.Add(definition);
            info.Definition = definition;
            _userTypeDefinitions[info.FullName] = definition;
            return;
        }

        if (info.Enum is not { } simpleEnum)
        {
            throw new InvalidOperationException($"type `{info.FullName}` has no Blood declaration");
        }

        var enumDefinition = new TypeDefinition(
            simpleEnum.Namespace,
            simpleEnum.Name,
            TypeAttributes.Public | TypeAttributes.Sealed,
            _module.ImportReference(typeof(Enum)));
        _module.Types.Add(enumDefinition);
        info.Definition = enumDefinition;
        _userTypeDefinitions[info.FullName] = enumDefinition;
    }

    private void PopulateTypeSkeleton(BloodTypeInfo info)
    {
        if (info.SkeletonPopulated)
        {
            return;
        }

        EnsureTypeDefinition(info);
        if (info.Struct is { } st)
        {
            var definition = info.Definition;
            foreach (var field in st.Fields)
            {
                var type = ResolveType(field.Type, st.Namespace);
                var fieldDef = new FieldDefinition(field.Name, FieldAttributes.Public, TypeRef(type));
                definition.Fields.Add(fieldDef);
                if (!info.Fields.TryAdd(field.Name, new BloodFieldInfo { Node = field, Type = type, Definition = fieldDef }))
                {
                    throw new InvalidOperationException($"duplicate field `{st.Name}.{field.Name}`");
                }
            }

            info.Constructor = AddDefaultConstructor(definition);
            info.SkeletonPopulated = true;
            return;
        }

        if (info.Enum is not { } en)
        {
            info.SkeletonPopulated = true;
            return;
        }

        if (info.IsSimpleEnum)
        {
            var definition = info.Definition;
            var valueField = new FieldDefinition(
                "value__",
                FieldAttributes.Public | FieldAttributes.SpecialName | FieldAttributes.RTSpecialName,
                _module.TypeSystem.Int32);
            definition.Fields.Add(valueField);

            for (var i = 0; i < en.Variants.Count; i++)
            {
                var variant = en.Variants[i];
                var literal = new FieldDefinition(
                    variant.Name,
                    FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                    definition);
                literal.Constant = i;
                definition.Fields.Add(literal);
                info.Variants[variant.Name] = new VariantInfo
                {
                    Node = variant,
                    Tag = i,
                    Fields = new Dictionary<string, BloodFieldInfo>(StringComparer.Ordinal),
                };
            }

            info.SkeletonPopulated = true;
            return;
        }

        var payloadDefinition = info.Definition;
        var tagField = new FieldDefinition("Tag", FieldAttributes.Public, _module.TypeSystem.Int32);
        payloadDefinition.Fields.Add(tagField);
        for (var i = 0; i < en.Variants.Count; i++)
        {
            var variant = en.Variants[i];
            var variantFields = new Dictionary<string, BloodFieldInfo>(StringComparer.Ordinal);
            foreach (var field in variant.Fields)
            {
                var type = ResolveType(field.Type, en.Namespace);
                var fieldDef = new FieldDefinition(
                    $"{variant.Name}__{field.Name}",
                    FieldAttributes.Public,
                    TypeRef(type));
                payloadDefinition.Fields.Add(fieldDef);
                variantFields[field.Name] = new BloodFieldInfo { Node = field, Type = type, Definition = fieldDef };
            }

            info.Variants[variant.Name] = new VariantInfo
            {
                Node = variant,
                Tag = i,
                Fields = variantFields,
            };
        }

        info.Constructor = AddDefaultConstructor(payloadDefinition);
        info.SkeletonPopulated = true;
    }

    private void CreateFunctions()
    {
        foreach (var original in _functions.Values.ToList())
        {
            var host = GetOrCreateNamespaceHost(original.Decl.Namespace);
            var isMain = ReferenceEquals(original, _main);
            var returnType = ResolveType(original.Decl.ReturnType, original.Decl.Namespace);
            var parameterTypes = original.Decl.Parameters
                .Select(p => ResolveType(p.Type, original.Decl.Namespace))
                .ToList();
            if (isMain)
            {
                if (original.Decl.Parameters.Count > 0)
                {
                    throw new InvalidOperationException("Blood `main` must not declare parameters in the managed backend");
                }

                if (returnType.Kind is not (BloodTypeKind.Unit or BloodTypeKind.U8 or BloodTypeKind.I32
                    or BloodTypeKind.I64 or BloodTypeKind.U64 or BloodTypeKind.I16 or BloodTypeKind.U16))
                {
                    throw new InvalidOperationException("Blood `main` must return () or an integer type");
                }
            }

            var methodName = isMain ? "Main" : original.Decl.Name.Replace('.', '_');
            var existing = host.Methods.Where(m => m.Name == methodName).ToList();
            if (existing.Any(m => m.Parameters.Count == original.Decl.Parameters.Count))
            {
                methodName = $"{methodName}_{existing.Count}";
            }

            var methodReturnType = isMain
                ? _module.TypeSystem.Int32
                : TypeRef(returnType);
            var attributes = MethodAttributes.Static | MethodAttributes.HideBySig
                | (original.Decl.IsPublic || isMain ? MethodAttributes.Public : MethodAttributes.Assembly);
            var method = new MethodDefinition(methodName, attributes, methodReturnType);
            method.HasThis = false;

            for (var i = 0; i < original.Decl.Parameters.Count; i++)
            {
                var parameter = original.Decl.Parameters[i];
                var parameterDef = new ParameterDefinition(
                    parameter.Name,
                    ParameterAttributes.None,
                    ParameterStorageTypeRef(parameterTypes[i], parameter.IsMut));
                method.Parameters.Add(parameterDef);
            }

            host.Methods.Add(method);
            var info = new FunctionInfo
            {
                Decl = original.Decl,
                ReturnType = returnType,
                ParameterTypes = parameterTypes,
                Method = method,
                HostType = host,
                IsMain = isMain,
            };
            _functions[info.Key] = info;
            if (isMain)
            {
                _main = info;
            }
        }
    }

    private TypeDefinition GetOrCreateNamespaceHost(string ns)
    {
        if (_namespaceHosts.TryGetValue(ns, out var existing))
        {
            return existing;
        }

        var hostName = ns.Length == 0
            ? "Root"
            : "Ns_" + SanitizeIdentifier(ns);
        var host = new TypeDefinition(
            "Blood.Generated",
            hostName,
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            _module.TypeSystem.Object);
        _module.Types.Add(host);
        _namespaceHosts[ns] = host;
        return host;
    }

    private void EmitTypeInitializers()
    {
        foreach (var type in _types.Values.ToList())
        {
            EmitTypeInitializer(type);
        }
    }

    private void EmitTypeInitializer(BloodTypeInfo type)
    {
        if (!_initializedTypeKeys.Add(type.FullName))
        {
            return;
        }

        if (type.Struct is { } st && type.Constructor is not null)
        {
            var method = type.Constructor;
            var body = new MethodBody(method);
            method.Body = body;
            body.InitLocals = true;
            var il = body.GetILProcessor();
            il.Emit(OpCodes.Ldarg_0);
            var objectCtor = _module.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!);
            il.Emit(OpCodes.Call, objectCtor);
            foreach (var field in type.Fields.Values)
            {
                if (field.Node.DefaultValue is null)
                {
                    continue;
                }

                il.Emit(OpCodes.Ldarg_0);
                EmitConstantExpr(field.Node.DefaultValue, st.Namespace, field.Type, il);
                il.Emit(OpCodes.Stfld, field.Definition);
            }

            il.Emit(OpCodes.Ret);
        }

        if (type.Enum is { } en && !type.IsSimpleEnum)
        {
            EmitPayloadEnumFactories(type, en);
        }
    }

    private void EmitPayloadEnumFactories(BloodTypeInfo info, EnumDecl en)
    {
        foreach (var variant in info.Variants.Values)
        {
            var method = new MethodDefinition(
                variant.Node.Name,
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                info.Definition);
            foreach (var field in variant.Fields.Values)
            {
                method.Parameters.Add(new ParameterDefinition(field.Node.Name, ParameterAttributes.None, TypeRef(field.Type)));
            }

            info.Definition.Methods.Add(method);
            variant.Factory = method;

            var body = new MethodBody(method);
            method.Body = body;
            body.InitLocals = true;
            var il = body.GetILProcessor();
            il.Emit(OpCodes.Newobj, info.Constructor!);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Ldc_I4, variant.Tag);
            var tagField = info.Definition.Fields.First(f => f.Name == "Tag");
            il.Emit(OpCodes.Stfld, tagField);
            for (var i = 0; i < variant.Fields.Count; i++)
            {
                var field = variant.Fields.Values.ElementAt(i);
                il.Emit(OpCodes.Dup);
                il.Emit(OpCodes.Ldarg, method.Parameters[i]);
                il.Emit(OpCodes.Stfld, field.Definition);
            }

            il.Emit(OpCodes.Ret);
        }
    }

    private void EmitFunctionBodies()
    {
        while (true)
        {
            var fn = _functions.Values.FirstOrDefault(f => !_emittedFunctionKeys.Contains(f.Key));
            if (fn is null)
            {
                break;
            }

            _emittedFunctionKeys.Add(fn.Key);
            if (fn.Decl.Body is null)
            {
                throw new InvalidOperationException($"function `{fn.Key}` has no body for the managed backend");
            }

            var body = new MethodBody(fn.Method);
            fn.Method.Body = body;
            body.InitLocals = true;
            var context = new MethodContext
            {
                Function = fn,
                Method = fn.Method,
                IL = body.GetILProcessor(),
            };

            for (var i = 0; i < fn.Decl.Parameters.Count; i++)
            {
                var param = fn.Decl.Parameters[i];
                context.Parameters[param.Name] = i;
                context.Variables[param.Name] = fn.ParameterTypes[i];
                if (param.IsMut && fn.ParameterTypes[i].Kind == BloodTypeKind.Str)
                {
                    context.MutableStringLocals.Add(param.Name);
                }
            }

            var returnsValue = fn.ReturnType.Kind != BloodTypeKind.Unit;
            var emitted = EmitBlockStatements(
                fn.Decl.Body,
                context,
                expected: returnsValue ? fn.ReturnType : null,
                keepValue: returnsValue);

            if (fn.IsMain)
            {
                if (returnsValue && emitted is not null)
                {
                    EmitConvert(emitted, BloodType.I32, context.IL);
                }
                else
                {
                    context.IL.Emit(OpCodes.Ldc_I4_0);
                }

                context.IL.Emit(OpCodes.Ret);
            }
            else if (!returnsValue)
            {
                context.IL.Emit(OpCodes.Ret);
            }
            else
            {
                if (emitted is not null)
                {
                    EmitConvert(emitted, fn.ReturnType, context.IL);
                }
                else
                {
                    EmitDefault(fn.ReturnType, context.IL);
                }

                context.IL.Emit(OpCodes.Ret);
            }

            if (context.ReturnEpilogue is not null)
            {
                context.IL.Append(context.ReturnEpilogue);
                if (context.ReturnLocal is not null)
                {
                    context.IL.Emit(OpCodes.Ldloc, context.ReturnLocal);
                }

                context.IL.Emit(OpCodes.Ret);
            }
        }
    }

    private MethodDefinition AddDefaultConstructor(TypeDefinition definition)
    {
        var ctor = new MethodDefinition(
            ".ctor",
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            _module.TypeSystem.Void);
        var body = new MethodBody(ctor);
        ctor.Body = body;
        var il = body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Call, _module.ImportReference(typeof(object).GetConstructor(Type.EmptyTypes)!));
        il.Emit(OpCodes.Ret);
        definition.Methods.Add(ctor);
        return ctor;
    }

    private TypeReference TypeRef(BloodType type) =>
        TypeSystem.GetTypeReference(_module, type, _userTypeDefinitions);

    private TypeReference ParameterStorageTypeRef(BloodType type, bool isMut) =>
        isMut && type.Kind == BloodTypeKind.Str
            ? _module.ImportReference(typeof(StringBuilder))
            : RequiresByRefParameter(type, isMut)
                ? new ByReferenceType(TypeRef(type))
                : TypeRef(type);

    private bool RequiresByRefParameter(BloodType type, bool isMut) =>
        isMut && type.Kind != BloodTypeKind.Str && (type.Kind == BloodTypeKind.User || IsValueType(type));

    private bool IsByRefParameter(FunctionInfo function, int index) =>
        RequiresByRefParameter(function.ParameterTypes[index], function.Decl.Parameters[index].IsMut);

    private BloodType ResolveType(
        TypeNode? node,
        string currentNamespace,
        IReadOnlyDictionary<string, TypeNode>? bindings = null)
    {
        if (node is null || node.IsUnit)
        {
            return BloodType.Unit;
        }

        if (bindings is not null
            && !node.IsFunctionType
            && !node.IsConstantArgument
            && node.ElementType is null
            && node.TupleItems.Count == 0
            && node.TypeArguments.Count == 0
            && bindings.TryGetValue(node.Name, out var replacement))
        {
            return ResolveType(replacement, currentNamespace, bindings);
        }

        if (node.IsConstantArgument)
        {
            throw new InvalidOperationException($"value type argument `{node.Name}` is not supported in this position");
        }

        if (node.IsFunctionType)
        {
            var parameters = node.FunctionParameters.Select(t => ResolveType(t, currentNamespace, bindings)).ToList();
            var returnType = ResolveType(node.FunctionReturnType, currentNamespace, bindings);
            return MakeFunctionBloodType(parameters, returnType);
        }

        if (node.TupleItems.Count > 0)
        {
            var itemTypes = node.TupleItems.Select(t => ResolveType(t, currentNamespace, bindings)).ToList();
            return MakeTupleType(itemTypes);
        }

        if (node.ElementType is not null)
        {
            var element = ResolveType(node.ElementType, currentNamespace, bindings);
            if (node.IsSlice && element.Kind == BloodTypeKind.U8)
            {
                return TypeSystem.FromClrType(typeof(ByteSlice));
            }
            return new BloodType(
                BloodTypeKind.Array,
                node.ArrayLength is null ? $"Slice<{element.Name}>" : $"Array<{element.Name}>",
                [element],
                element,
                node.ArrayLength,
                element.ClrType?.MakeArrayType());
        }

        var name = node.Name;
        if (TypeSystem.TryPrimitive(name, out var primitive))
        {
            return primitive;
        }

        if (name is "Vec" or "std.Vec" or "dotnet.Vec")
        {
            var arg = ResolveTypeArgument(node, 0, currentNamespace, BloodType.Any, bindings);
            return BloodType.Vec(arg);
        }

        if (name is "buf" or "std.buf")
        {
            var arg = ResolveTypeArgument(node, 0, currentNamespace, BloodType.Any, bindings);
            return BloodType.Vec(arg);
        }

        if (name is "simd" or "std.simd")
        {
            return TryResolveByteSimdType(node, currentNamespace, bindings, out var byteSimd)
                ? byteSimd
                : BloodType.Any;
        }

        if (name is "Option" or "std.Option" or "dotnet.Option")
        {
            var arg = ResolveTypeArgument(node, 0, currentNamespace, BloodType.Any, bindings);
            return new BloodType(BloodTypeKind.Option, "Option", [arg], arg);
        }

        if (name is "Result" or "std.Result" or "dotnet.Result")
        {
            var ok = ResolveTypeArgument(node, 0, currentNamespace, BloodType.Any, bindings);
            var err = ResolveTypeArgument(node, 1, currentNamespace, BloodType.Any, bindings);
            return new BloodType(BloodTypeKind.Result, "Result", [ok, err], ok);
        }

        if (name is "Map" or "std.Map" or "dotnet.Map")
        {
            var key = ResolveTypeArgument(node, 0, currentNamespace, BloodType.Any, bindings);
            var value = ResolveTypeArgument(node, 1, currentNamespace, BloodType.Any, bindings);
            return MakeMapType(key, value);
        }

        if (name is "Box" or "std.Box" or "dotnet.Box")
        {
            var element = ResolveTypeArgument(node, 0, currentNamespace, BloodType.Any, bindings);
            return MakeBoxType(element);
        }

        if (name == "std.Set" || (name == "Set" && node.TypeArguments.Count > 0))
        {
            var element = ResolveTypeArgument(node, 0, currentNamespace, BloodType.Any, bindings);
            return MakeSetType(element);
        }

        if (name.StartsWith("std.", StringComparison.Ordinal)
            && _resolver.TryResolveType(name, out var runtimeStdType))
        {
            return TypeSystem.FromClrType(runtimeStdType);
        }

        if (TryResolveGenericUserType(name, node.TypeArguments, currentNamespace, bindings, out var genericUser))
        {
            return genericUser;
        }

        if (TryResolveUserType(name, currentNamespace, out var user))
        {
            return new BloodType(BloodTypeKind.User, user.FullName);
        }

        if (name.StartsWith("System.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.", StringComparison.Ordinal)
            || name.StartsWith("dotnet.", StringComparison.Ordinal)
            || char.IsUpper(name[0]))
        {
            var clrArgs = node.TypeArguments.Select(arg => ResolveType(arg, currentNamespace, bindings).ClrType ?? typeof(object)).ToList();
            var clr = _resolver.ResolveType(name, clrArgs.Count > 0 ? clrArgs : null);
            return TypeSystem.FromClrType(clr);
        }

        throw new InvalidOperationException($"unknown Blood type `{name}`");
    }

    private BloodType ResolveTypeArgument(
        TypeNode node,
        int index,
        string currentNamespace,
        BloodType fallback,
        IReadOnlyDictionary<string, TypeNode>? bindings = null) =>
        node.TypeArguments.Count > index
            ? ResolveType(node.TypeArguments[index], currentNamespace, bindings)
            : fallback;

    private bool TryResolveUserType(string name, string currentNamespace, out BloodTypeInfo info)
    {
        var normalized = name.StartsWith("dotnet.", StringComparison.Ordinal) ? name["dotnet.".Length..] : name;
        if (_types.TryGetValue(normalized, out info!))
        {
            return true;
        }

        if (currentNamespace.Length > 0 && _types.TryGetValue(currentNamespace + "." + normalized, out info!))
        {
            return true;
        }

        var leaf = normalized.Split('.').Last();
        var matches = _types.Values.Where(t => t.FullName.Split('.').Last() == leaf).ToList();
        if (matches.Count == 1)
        {
            info = matches[0];
            return true;
        }

        info = null!;
        return false;
    }

    private FunctionInfo ResolveFunction(string name, string currentNamespace)
    {
        if (_functions.TryGetValue(name, out var direct))
        {
            return direct;
        }

        if (_functions.TryGetValue(currentNamespace + "." + name, out var local))
        {
            return local;
        }

        if (currentNamespace.Length > 0 && _functions.TryGetValue(currentNamespace + "." + name, out var nested))
        {
            return nested;
        }

        var suffix = "." + name;
        var matches = _functions.Values.Where(f => f.Key.EndsWith(suffix, StringComparison.Ordinal)).ToList();
        if (matches.Count == 1)
        {
            return matches[0];
        }

        throw new InvalidOperationException($"unknown Blood function `{name}`");
    }

    internal static string ComposeKey(string ns, string name) =>
        ns.Length == 0 ? name : ns + "." + name;

    internal static string ComposeDeclKey(string ns, string name) =>
        ns.Length == 0 || name == ns || name.StartsWith(ns + ".", StringComparison.Ordinal)
            ? name
            : ns + "." + name;

    private static string NormalizeNamespace(string inheritedNamespace, string declaredNamespace)
    {
        if (inheritedNamespace.Length == 0)
        {
            return declaredNamespace;
        }

        if (declaredNamespace.Length == 0)
        {
            return inheritedNamespace;
        }

        return declaredNamespace.StartsWith(inheritedNamespace + ".", StringComparison.Ordinal)
            ? declaredNamespace
            : inheritedNamespace + "." + declaredNamespace;
    }

    private static string CombineNamespace(string a, string b) =>
        a.Length == 0 ? b : b.Length == 0 ? a : a + "." + b;

    private static string SanitizeIdentifier(string value)
    {
        var chars = value.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray();
        var result = new string(chars);
        return result.Length == 0 || char.IsDigit(result[0]) ? "_" + result : result;
    }

    private static BloodType MakeTupleType(IReadOnlyList<BloodType> itemTypes)
    {
        var clrItems = itemTypes.Select(t => t.ClrType ?? typeof(object)).ToList();
        var clrType = MakeValueTupleClrType(clrItems);
        return TypeSystem.FromClrType(clrType) with { Arguments = itemTypes };
    }

    private static Type MakeValueTupleClrType(IReadOnlyList<Type> itemTypes)
    {
        if (itemTypes.Count == 0)
        {
            throw new InvalidOperationException("tuples must contain at least one slot");
        }

        if (itemTypes.Count == 1)
        {
            return typeof(ValueTuple<>).MakeGenericType(itemTypes[0]);
        }

        if (itemTypes.Count <= 7)
        {
            var tupleDef = itemTypes.Count switch
            {
                2 => typeof(ValueTuple<,>),
                3 => typeof(ValueTuple<,,>),
                4 => typeof(ValueTuple<,,,>),
                5 => typeof(ValueTuple<,,,,>),
                6 => typeof(ValueTuple<,,,,,>),
                7 => typeof(ValueTuple<,,,,,,>),
                _ => throw new InvalidOperationException("unsupported tuple arity"),
            };
            return tupleDef.MakeGenericType(itemTypes.ToArray());
        }

        var rest = MakeValueTupleClrType(itemTypes.Skip(7).ToList());
        var args = itemTypes.Take(7).Append(rest).ToArray();
        return typeof(ValueTuple<,,,,,,,>).MakeGenericType(args);
    }

    private static bool IsValueTupleType(Type? type) =>
        type is { IsGenericType: true }
        && type.FullName?.StartsWith("System.ValueTuple`", StringComparison.Ordinal) == true;

    private static List<Type> FlattenTupleClrTypes(Type type)
    {
        var args = type.GetGenericArguments().ToList();
        if (args.Count == 8 && IsValueTupleType(args[7]))
        {
            var rest = args[7];
            args.RemoveAt(7);
            args.AddRange(FlattenTupleClrTypes(rest));
        };

        return args;
    }

    private static Type GetTupleElementClrType(Type type, int index)
    {
        var args = type.GetGenericArguments();
        if (index >= 7)
        {
            if (args.Length != 8 || !IsValueTupleType(args[7]))
            {
                throw new InvalidOperationException($"tuple element {index} is out of range");
            }

            return GetTupleElementClrType(args[7], index - 7);
        }

        if (index >= args.Length)
        {
            throw new InvalidOperationException($"tuple element {index} is out of range");
        }

        return args[index];
    }

    private static BloodType TupleElementType(BloodType type, int index)
    {
        if (index < type.Args.Count)
        {
            return type.Args[index];
        }

        if (type.ClrType is null)
        {
            throw new InvalidOperationException($"tuple element {index} has no runtime type");
        }

        return TypeSystem.FromClrType(GetTupleElementClrType(type.ClrType, index));
    }

    private static BloodType MakeMapType(BloodType key, BloodType value)
    {
        var clrType = typeof(BloodMap<,>).MakeGenericType(
            key.ClrType ?? typeof(object),
            value.ClrType ?? typeof(object));
        return new BloodType(
            BloodTypeKind.Dotnet,
            "Map",
            [key, value],
            ClrType: clrType);
    }

    private static BloodType MakeSetType(BloodType element)
    {
        var clrType = typeof(BloodSet<>).MakeGenericType(element.ClrType ?? typeof(object));
        return new BloodType(
            BloodTypeKind.Dotnet,
            "Set",
            [element],
            element,
            ClrType: clrType);
    }

    private static BloodType MakeBoxType(BloodType element)
    {
        var clrType = typeof(Box<>).MakeGenericType(element.ClrType ?? typeof(object));
        return new BloodType(
            BloodTypeKind.Dotnet,
            "Box",
            [element],
            element,
            ClrType: clrType);
    }

    private static bool IsBoxType(BloodType? type) =>
        type is { Kind: BloodTypeKind.Dotnet, ClrType: { IsGenericType: true } clr }
        && clr.GetGenericTypeDefinition() == typeof(Box<>);

    private static bool IsSetType(BloodType? type) =>
        type is { Kind: BloodTypeKind.Dotnet, ClrType: { IsGenericType: true } clr }
        && clr.GetGenericTypeDefinition() == typeof(BloodSet<>);

    private bool IsValueType(BloodType type) => type.Kind switch
    {
        BloodTypeKind.User => _types.TryGetValue(type.Name, out var info) && info.IsSimpleEnum,
        BloodTypeKind.Dotnet => type.ClrType?.IsValueType == true,
        BloodTypeKind.Str or BloodTypeKind.Vec or BloodTypeKind.Array or BloodTypeKind.Function
            or BloodTypeKind.Any or BloodTypeKind.Unit => false,
        _ => type.ClrType?.IsValueType != false,
    };
}
