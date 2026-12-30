using Mono.Cecil;
using Mono.Cecil.Cil;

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

internal sealed partial class BirCompiler
{
    private readonly BirModule bir;
    private readonly ModuleDefinition module;
    private readonly BirDelegates delegates;
    private readonly Dictionary<int, TypeReference> types = [];
    private readonly Dictionary<int, TypeDefinition> definitions = [];
    private readonly Dictionary<(int Def, int Variant), FieldDefinition[]> fields = [];
    private readonly Dictionary<int, MethodDefinition> methods = [];
    private readonly HashSet<int> special = [];
    private readonly Queue<BirFunction> pending = [];
    private readonly TypeDefinition owner;
    private readonly string? entryName;

    private BirCompiler(BirModule bir, ModuleDefinition module, ManagedCompileOptions options, string? entryName)
    {
        this.bir = bir;
        this.module = module;
        this.entryName = entryName;
        delegates = new BirDelegates(module, options.References);
        owner = new TypeDefinition("Blood.Generated", "Program", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed,
            module.TypeSystem.Object);
        module.Types.Add(owner);
    }

    public static ManagedCompileResult Compile(BirModule bir, ManagedCompileOptions options, string? entryName,
        IReadOnlyDictionary<string, string> bindings)
    {
        using var assembly = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(options.AssemblyName, new Version(1, 0, 0, 0)), options.AssemblyName + ".dll",
            new ModuleParameters { Kind = ModuleKind.Dll, ReflectionImporterProvider = new FrameworkImporterProvider() });
        var compiler = new BirCompiler(bir, assembly.MainModule, options, entryName);
        var root = compiler.Declare(bir.Entry);
        while (compiler.pending.TryDequeue(out var function))
        {
            if (compiler.special.Contains(function.Id))
                compiler.EmitSpecial(function);
            else
                new Body(compiler, function).Emit();
        }
        if (bindings.Count > 0 || entryName is null || entryName.EndsWith(".main", StringComparison.Ordinal))
            compiler.EmitMain(root, bindings);
        Directory.CreateDirectory(Path.GetDirectoryName(options.OutputPath)!);
        assembly.Write(options.OutputPath);
        return new(options.OutputPath, compiler.module.EntryPoint != null, compiler.methods.Count, compiler.definitions.Count);
    }

    private void EmitMain(MethodDefinition root, IReadOnlyDictionary<string, string> bindings)
    {
        if (root.Parameters.Count != bindings.Count)
            throw new InvalidOperationException("every entry parameter must have exactly one --bind NAME=TYPE.METHOD");
        var main = new MethodDefinition("Main", MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Int32);
        owner.Methods.Add(main);
        var il = main.Body.GetILProcessor();
        foreach (var p in root.Parameters)
        {
            if (!bindings.TryGetValue(p.Name, out var target))
                throw new InvalidOperationException($"missing binding for `{p.Name}`");
            delegates.Bind(il, p.ParameterType, target);
        }
        il.Emit(OpCodes.Call, root);
        var f = bir.Functions[bir.Entry];
        if (f.Fails)
        {
            if (root.ReturnType is not TypeDefinition resultType)
                throw new InvalidOperationException("fallible entry result must be a nominal enum");
            var result = new VariableDefinition(resultType);
            main.Body.InitLocals = true;
            main.Body.Variables.Add(result);
            il.Emit(OpCodes.Stloc, result);
            il.Emit(OpCodes.Ldloca, result);
            il.Emit(OpCodes.Ldfld, resultType.Fields[0]);
            var failed = Instruction.Create(OpCodes.Nop);
            il.Emit(OpCodes.Brtrue, failed);
            EmitEntrySuccess(f, result, il);
            il.Append(failed);
            il.Emit(OpCodes.Call, module.ImportReference(
                typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.FailEntry))!));
            il.Emit(OpCodes.Ret);
            module.EntryPoint = main;
            return;
        }
        switch (root.ReturnType.MetadataType)
        {
            case MetadataType.Void: il.Emit(OpCodes.Ldc_I4_0); break;
            case MetadataType.Byte:
            case MetadataType.Int32: break;
            default: throw new InvalidOperationException("managed entry must return (), u8 or i32");
        }
        il.Emit(OpCodes.Ret);
        module.EntryPoint = main;
    }

    private void EmitEntrySuccess(BirFunction f, VariableDefinition result, ILProcessor il)
    {
        var def = EnumDef(f.Result);
        if (def is null || !bir.Enums.TryGetValue(def.Value, out var variants) || variants.Length == 0)
            throw new InvalidOperationException("fallible entry result must be a nominal enum");
        var ok = variants[0].Fields;
        if (ok.Length == 0 || IsTypeNode(ok[0].Type, 0))
        {
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return;
        }
        if (ok.Length != 1 || !IsTypeNode(ok[0].Type, 2) || ScalarTag(ok[0].Type) != 0)
            throw new InvalidOperationException("managed entry Ok payload must be () or u8");
        il.Emit(OpCodes.Ldloca, result);
        il.Emit(OpCodes.Ldfld, fields[(def.Value, 0)][0]);
        il.Emit(OpCodes.Ret);
    }

    private bool IsTypeNode(int id, int tag) => new BirReader(bir.Types[id]).Int() == tag;

    private int? EnumDef(int id)
    {
        var r = new BirReader(bir.Types[id]);
        if (r.Int() != 4) return null;
        var def = r.Int();
        r.End();
        return def;
    }

    private int ScalarTag(int id)
    {
        var r = new BirReader(bir.Types[id]);
        if (r.Int() != 2) throw new InvalidOperationException("expected scalar type");
        var scalar = r.Int();
        r.End();
        return scalar;
    }

    private MethodDefinition Declare(int id)
    {
        if (methods.TryGetValue(id, out var method)) return method;
        if (!bir.Functions.TryGetValue(id, out var f))
            throw new InvalidOperationException($"missing BIR definition {id}");
        bool root = id == bir.Entry;
        string name = root ? entryName?.Split('.').Last() ?? "main" : $"fn_{id}";
        var visibility = root ? MethodAttributes.Public : MethodAttributes.Private;
        method = new MethodDefinition(name, MethodAttributes.Static | visibility, TypeOf(f.Result));
        foreach (var p in f.Params)
        {
            TypeReference t = Storage(p.Type);
            if (p.Convention == 1) t = new ByReferenceType(t);
            method.Parameters.Add(new ParameterDefinition(p.Name, ParameterAttributes.None, t));
        }
        owner.Methods.Add(method);
        methods.Add(id, method);
        if (Name(id) is "std.write_stdio" or "std.write_std_raw")
            special.Add(id);
        pending.Enqueue(f);
        return method;
    }

    private void EmitSpecial(BirFunction f)
    {
        var host = methods[f.Id];
        host.Body.InitLocals = true;
        var il = host.Body.GetILProcessor();
        var arguments = host.Parameters;
        if (arguments.Count < 3)
            throw new InvalidOperationException($"unexpected host bridge signature for {Name(f.Id)}");
        if (arguments[0].ParameterType is TypeDefinition outputEnum)
        {
            il.Emit(OpCodes.Ldarg, arguments[0]);
            il.Emit(OpCodes.Ldfld, outputEnum.Fields[0]);
        }
        else
        {
            il.Emit(OpCodes.Ldarg, arguments[0]);
            il.Emit(OpCodes.Conv_U4);
        }
        il.Emit(OpCodes.Ldarg, arguments[1]);
        il.Emit(OpCodes.Call, module.ImportReference(
            typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.WriteStdio))!));
        var written = new VariableDefinition(module.TypeSystem.UInt64);
        host.Body.Variables.Add(written);
        il.Emit(OpCodes.Stloc, written);
        il.Emit(OpCodes.Ldarg, arguments[2]);
        il.Emit(OpCodes.Ldloc, written);
        il.Emit(OpCodes.Stind_I8);
        if (host.ReturnType.MetadataType == MetadataType.Void)
        {
            il.Emit(OpCodes.Ret);
            return;
        }

        var result = new VariableDefinition(host.ReturnType);
        host.Body.Variables.Add(result);
        il.Emit(OpCodes.Ldloca, result);
        il.Emit(OpCodes.Initobj, host.ReturnType);
        il.Emit(OpCodes.Ldloc, result);
        il.Emit(OpCodes.Ret);
    }

    private string Name(int id) => bir.Names.GetValueOrDefault(id, $"definition {id}");

    private TypeReference Storage(int id)
    {
        var t = TypeOf(id);
        return t.MetadataType == MetadataType.Void ? module.TypeSystem.Byte : t;
    }

    private TypeReference Scalar(int tag) => tag switch
    {
        0 => module.TypeSystem.Byte, 1 => module.TypeSystem.UInt16, 2 => module.TypeSystem.UInt32, 3 => module.TypeSystem.UInt64,
        4 => module.TypeSystem.SByte, 5 => module.TypeSystem.Int16, 6 => module.TypeSystem.Int32, 7 => module.TypeSystem.Int64,
        8 => module.TypeSystem.Single, 9 => module.TypeSystem.Double,
        _ => throw new InvalidOperationException($"unsupported BIR scalar {tag}")
    };

    private TypeReference TypeOf(int id)
    {
        if (types.TryGetValue(id, out var type)) return type;
        var r = new BirReader(bir.Types[id]);
        int tag = r.Int();
        switch (tag)
        {
            case 0: type = module.TypeSystem.Void; break;
            case 1: type = module.TypeSystem.Boolean; break;
            case 2: type = Scalar(r.Int()); break;
            case 3: case 4: type = Nominal(r.Int(), tag == 4); break;
            case 5:
                var items = r.Many(r.Int);
                var tuple = NewValueType($"Tuple_{id}");
                fields.Add((~id, -1), AddFields(tuple, items.Select((item, i) => new BirField($"Item{i + 1}", item, false)), ""));
                type = tuple;
                break;
            case 6: type = new ArrayType(Storage(r.Int()), checked((int)r.Int())); break;
            case 7: type = ClosedGeneric(typeof(Blood.Runtime.Slice<>), Storage(r.Int())); break;
            case 8: type = module.TypeSystem.String; break;
            case 9: type = ClosedGeneric(typeof(Blood.Runtime.Buffer<>), Storage(r.Int())); break;
            case 10: case 11:
                var args = r.Many(() =>
                {
                    var t = Storage(r.Int());
                    if (r.Int() == 1) throw new InvalidOperationException("mutable delegate arguments are unsupported");
                    return t;
                });
                type = delegates.Delegate(args, TypeOf(r.Int()));
                if (tag == 11 && r.Bool()) throw new InvalidOperationException("fallible delegate is unsupported");
                break;
            case 13: case 14: type = new ByReferenceType(Storage(r.Int())); break;
            default: throw new InvalidOperationException($"unsupported BIR type tag {tag} at type {id}");
        }
        r.End();
        return types[id] = type;
    }

    private GenericInstanceType ClosedGeneric(Type open, TypeReference argument)
    {
        var closed = new GenericInstanceType(module.ImportReference(open));
        closed.GenericArguments.Add(argument);
        return closed;
    }

    private static TypeReference ElementOf(TypeReference collection)
    {
        if (collection is GenericInstanceType { GenericArguments.Count: 1 } generic)
            return generic.GenericArguments[0];
        throw new InvalidOperationException($"missing buffer element type on {collection.FullName}");
    }

    private MethodReference Member(TypeReference owner, Type open, string name)
    {
        var imported = module.ImportReference(open.GetMethod(name)!);
        var closed = owner as GenericInstanceType;
        var member = new MethodReference(imported.Name, Substitute(imported.ReturnType, closed), owner)
        {
            HasThis = imported.HasThis,
            ExplicitThis = imported.ExplicitThis,
            CallingConvention = imported.CallingConvention,
        };
        foreach (var parameter in imported.Parameters)
            member.Parameters.Add(new ParameterDefinition(Substitute(parameter.ParameterType, closed)));
        return member;
    }

    private TypeReference Substitute(TypeReference type, GenericInstanceType? owner)
    {
        if (owner is null) return type;
        if (type is GenericParameter parameter && parameter.Type == GenericParameterType.Type)
            return owner.GenericArguments[parameter.Position];
        if (type is ByReferenceType reference)
            return new ByReferenceType(Substitute(reference.ElementType, owner));
        if (type is ArrayType array)
            return new ArrayType(Substitute(array.ElementType, owner), array.Rank);
        if (type is GenericInstanceType generic)
        {
            var result = new GenericInstanceType(generic.ElementType);
            foreach (var argument in generic.GenericArguments)
                result.GenericArguments.Add(Substitute(argument, owner));
            return result;
        }

        return type;
    }

    private MethodReference BufferMethod(TypeReference buffer, string name) =>
        Member(buffer, typeof(Blood.Runtime.Buffer<>), name);

    private MethodReference StaticMethod(TypeReference owner, Type open, string name) =>
        Member(owner, open, name);

    private TypeDefinition NewValueType(string name)
    {
        var result = new TypeDefinition("Blood.Generated", name,
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout, module.ImportReference(typeof(ValueType)));
        module.Types.Add(result);
        return result;
    }

    private TypeDefinition Nominal(int id, bool isEnum)
    {
        if (definitions.TryGetValue(id, out var type)) return type;
        type = NewValueType($"Type_{id}");
        definitions.Add(id, type);
        if (isEnum)
        {
            type.Fields.Add(new FieldDefinition("Tag", FieldAttributes.Public, module.TypeSystem.UInt32));
            var variants = bir.Enums[id];
            for (int i = 0; i < variants.Length; i++)
                fields.Add((id, i), AddFields(type, variants[i].Fields, variants[i].Name + "_"));
        }
        else fields.Add((id, -1), AddFields(type, bir.Structs[id], ""));
        return type;
    }

    private FieldDefinition[] AddFields(TypeDefinition type, IEnumerable<BirField> defs, string prefix) =>
        defs.Select(f =>
        {
            var field = new FieldDefinition(prefix + f.Name, f.Private ? FieldAttributes.Assembly : FieldAttributes.Public, Storage(f.Type));
            type.Fields.Add(field);
            return field;
        }).ToArray();

    private FieldDefinition Field(TypeReference type, int variant, int index)
    {
        var parent = type is ByReferenceType reference ? reference.ElementType : type;
        if (variant == -1 && parent is TypeDefinition def) return def.Fields[index];
        foreach (var (key, group) in fields)
            if (key.Variant == variant && group.Length > index && group[index].DeclaringType == parent) return group[index];
        throw new InvalidOperationException($"missing BIR field {index} of {parent}");
    }
}
