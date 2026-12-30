using Blood.Runtime;
using Mono.Cecil;

namespace Blood.Dotnet;

internal enum BloodTypeKind
{
    Unit,
    Bool,
    I8,
    I16,
    I32,
    I64,
    U8,
    U16,
    U32,
    U64,
    ISize,
    USize,
    F16,
    F32,
    F64,
    Str,
    Vec,
    Option,
    Result,
    Array,
    User,
    Dotnet,
    Function,
    Any,
}

internal sealed record BloodType(
    BloodTypeKind Kind,
    string Name = "",
    IReadOnlyList<BloodType>? Arguments = null,
    BloodType? Element = null,
    int? ArrayLength = null,
    Type? ClrType = null)
{
    public static readonly BloodType Unit = new(BloodTypeKind.Unit, "()");
    public static readonly BloodType Bool = new(BloodTypeKind.Bool, "bool", ClrType: typeof(bool));
    public static readonly BloodType I8 = new(BloodTypeKind.I8, "i8", ClrType: typeof(sbyte));
    public static readonly BloodType I16 = new(BloodTypeKind.I16, "i16", ClrType: typeof(short));
    public static readonly BloodType I32 = new(BloodTypeKind.I32, "i32", ClrType: typeof(int));
    public static readonly BloodType I64 = new(BloodTypeKind.I64, "i64", ClrType: typeof(long));
    public static readonly BloodType U8 = new(BloodTypeKind.U8, "u8", ClrType: typeof(byte));
    public static readonly BloodType U16 = new(BloodTypeKind.U16, "u16", ClrType: typeof(ushort));
    public static readonly BloodType U32 = new(BloodTypeKind.U32, "u32", ClrType: typeof(uint));
    public static readonly BloodType U64 = new(BloodTypeKind.U64, "u64", ClrType: typeof(ulong));
    public static readonly BloodType ISize = new(BloodTypeKind.ISize, "isize", ClrType: typeof(nint));
    public static readonly BloodType USize = new(BloodTypeKind.USize, "usize", ClrType: typeof(nuint));
    public static readonly BloodType F16 = new(BloodTypeKind.F16, "f16", ClrType: typeof(Half));
    public static readonly BloodType F32 = new(BloodTypeKind.F32, "f32", ClrType: typeof(float));
    public static readonly BloodType F64 = new(BloodTypeKind.F64, "f64", ClrType: typeof(double));
    public static readonly BloodType Str = new(BloodTypeKind.Str, "str", ClrType: typeof(string));
    public static readonly BloodType Any = new(BloodTypeKind.Any, "any", ClrType: typeof(object));

    public IReadOnlyList<BloodType> Args => Arguments ?? [];
    public bool IsNumeric => Kind is >= BloodTypeKind.I8 and <= BloodTypeKind.F64;
    public bool IsInteger => Kind is >= BloodTypeKind.I8 and <= BloodTypeKind.USize;
    public bool IsFloat => Kind is BloodTypeKind.F16 or BloodTypeKind.F32 or BloodTypeKind.F64;
    public bool IsSignedInteger => Kind is BloodTypeKind.I8 or BloodTypeKind.I16 or BloodTypeKind.I32
        or BloodTypeKind.I64 or BloodTypeKind.ISize;
    public bool IsReferenceType => Kind is BloodTypeKind.Str or BloodTypeKind.Vec or BloodTypeKind.Array
        or BloodTypeKind.User or BloodTypeKind.Dotnet or BloodTypeKind.Function;

    public static BloodType Vec(BloodType element) =>
        new(BloodTypeKind.Vec, "Vec", [element], element,
            ClrType: typeof(List<>).MakeGenericType(element.ClrType ?? typeof(object)));

    public static BloodType Array(BloodType element) =>
        new(
            BloodTypeKind.Array,
            $"Slice<{element.Name}>",
            [element],
            element,
            ClrType: element.ClrType?.MakeArrayType());
}

internal static class TypeSystem
{
    private static readonly Dictionary<string, BloodType> Primitives = new(StringComparer.Ordinal)
    {
        ["()"] = BloodType.Unit,
        ["unit"] = BloodType.Unit,
        ["void"] = BloodType.Unit,
        ["bool"] = BloodType.Bool,
        ["i8"] = BloodType.I8,
        ["i16"] = BloodType.I16,
        ["i32"] = BloodType.I32,
        ["i64"] = BloodType.I64,
        ["u8"] = BloodType.U8,
        ["u16"] = BloodType.U16,
        ["u32"] = BloodType.U32,
        ["u64"] = BloodType.U64,
        ["isize"] = BloodType.ISize,
        ["usize"] = BloodType.USize,
        ["f16"] = BloodType.F16,
        ["f32"] = BloodType.F32,
        ["f64"] = BloodType.F64,
        ["str"] = BloodType.Str,
        ["string"] = BloodType.Str,
    };

    public static bool TryPrimitive(string name, out BloodType type) =>
        Primitives.TryGetValue(name, out type!);

    public static BloodType FromClrType(Type type)
    {
        if (type == typeof(void)) return BloodType.Unit;
        if (type == typeof(bool)) return BloodType.Bool;
        if (type == typeof(sbyte)) return BloodType.I8;
        if (type == typeof(short)) return BloodType.I16;
        if (type == typeof(int)) return BloodType.I32;
        if (type == typeof(long)) return BloodType.I64;
        if (type == typeof(byte)) return BloodType.U8;
        if (type == typeof(ushort)) return BloodType.U16;
        if (type == typeof(uint)) return BloodType.U32;
        if (type == typeof(ulong)) return BloodType.U64;
        if (type == typeof(nint)) return BloodType.ISize;
        if (type == typeof(nuint)) return BloodType.USize;
        if (type == typeof(Half)) return BloodType.F16;
        if (type == typeof(float)) return BloodType.F32;
        if (type == typeof(double)) return BloodType.F64;
        if (type == typeof(string)) return BloodType.Str;

        if (type.IsArray)
        {
            var elem = FromClrType(type.GetElementType()!);
            var rank = type.GetArrayRank();
            return new BloodType(
                BloodTypeKind.Array,
                rank == 1 ? $"Slice<{elem.Name}>" : $"Array<{elem.Name}>",
                [elem],
                elem,
                rank == 1 ? null : rank,
                type);
        }

        if (typeof(Delegate).IsAssignableFrom(type))
        {
            var invoke = type.GetMethod("Invoke")!;
            var arguments = invoke.GetParameters()
                .Select(p => FromClrType(p.ParameterType))
                .Append(FromClrType(invoke.ReturnType))
                .ToList();
            return new BloodType(BloodTypeKind.Function, "fn", arguments, ClrType: type);
        }

        if (type.IsGenericType)
        {
            var def = type.GetGenericTypeDefinition();
            var genericArgs = type.GetGenericArguments().Select(FromClrType).ToList();
            if (def == typeof(List<>))
            {
                return new BloodType(BloodTypeKind.Vec, "Vec", genericArgs, genericArgs[0], ClrType: type);
            }

            if (def == typeof(BloodMap<,>))
            {
                return new BloodType(
                    BloodTypeKind.Dotnet,
                    "Map",
                    genericArgs,
                    ClrType: type);
            }

            if (def == typeof(BloodSet<>))
            {
                return new BloodType(
                    BloodTypeKind.Dotnet,
                    "Set",
                    genericArgs,
                    genericArgs[0],
                    ClrType: type);
            }

            if (def == typeof(Option<>))
            {
                return new BloodType(BloodTypeKind.Option, "Option", genericArgs, genericArgs[0], ClrType: type);
            }

            if (def == typeof(Result<,>))
            {
                return new BloodType(BloodTypeKind.Result, "Result", genericArgs, genericArgs[0], ClrType: type);
            }
        }

        return new BloodType(BloodTypeKind.Dotnet, type.FullName ?? type.Name, ClrType: type);
    }

    public static string Display(BloodType type)
    {
        if (type.Kind == BloodTypeKind.Vec) return $"Vec<{Display(type.Args[0])}>";
        if (type.Kind == BloodTypeKind.Option) return $"Option<{Display(type.Args[0])}>";
        if (type.Kind == BloodTypeKind.Result) return $"Result<{Display(type.Args[0])}, {Display(type.Args[1])}>";
        if (type.Kind == BloodTypeKind.Array) return $"[{Display(type.Element!)}]";
        if (type.Kind == BloodTypeKind.Function) return type.ClrType?.Name ?? "fn";
        return type.Name;
    }

    public static TypeReference GetTypeReference(
        ModuleDefinition module,
        BloodType type,
        IReadOnlyDictionary<string, TypeDefinition> userTypes)
    {
        switch (type.Kind)
        {
            case BloodTypeKind.Unit: return module.TypeSystem.Void;
            case BloodTypeKind.Bool: return module.TypeSystem.Boolean;
            case BloodTypeKind.I8: return module.TypeSystem.SByte;
            case BloodTypeKind.I16: return module.TypeSystem.Int16;
            case BloodTypeKind.I32: return module.TypeSystem.Int32;
            case BloodTypeKind.I64: return module.TypeSystem.Int64;
            case BloodTypeKind.U8: return module.TypeSystem.Byte;
            case BloodTypeKind.U16: return module.TypeSystem.UInt16;
            case BloodTypeKind.U32: return module.TypeSystem.UInt32;
            case BloodTypeKind.U64: return module.TypeSystem.UInt64;
            case BloodTypeKind.ISize: return module.TypeSystem.IntPtr;
            case BloodTypeKind.USize: return module.TypeSystem.UIntPtr;
            case BloodTypeKind.F16: return module.ImportReference(typeof(Half));
            case BloodTypeKind.F32: return module.TypeSystem.Single;
            case BloodTypeKind.F64: return module.TypeSystem.Double;
            case BloodTypeKind.Str: return module.TypeSystem.String;
            case BloodTypeKind.Any: return module.TypeSystem.Object;
            case BloodTypeKind.Vec:
            {
                var list = module.ImportReference(typeof(List<>));
                var instance = new GenericInstanceType(list);
                instance.GenericArguments.Add(GetTypeArgumentReference(module, type.Args[0], userTypes));
                return instance;
            }
            case BloodTypeKind.Option:
            {
                var option = module.ImportReference(typeof(Option<>));
                var instance = new GenericInstanceType(option);
                instance.GenericArguments.Add(GetTypeArgumentReference(module, type.Args[0], userTypes));
                return instance;
            }
            case BloodTypeKind.Result:
            {
                var result = module.ImportReference(typeof(Result<,>));
                var instance = new GenericInstanceType(result);
                instance.GenericArguments.Add(GetTypeArgumentReference(module, type.Args[0], userTypes));
                instance.GenericArguments.Add(GetTypeArgumentReference(module, type.Args[1], userTypes));
                return instance;
            }
            case BloodTypeKind.Array:
                return new ArrayType(GetTypeArgumentReference(module, type.Element!, userTypes));
            case BloodTypeKind.User:
                return userTypes.TryGetValue(type.Name, out var userType)
                    ? userType
                    : throw new InvalidOperationException($"unknown Blood type `{type.Name}`");
            case BloodTypeKind.Dotnet:
            case BloodTypeKind.Function:
            {
                var clr = type.ClrType!;
                if (!clr.IsGenericType)
                {
                    return module.ImportReference(clr);
                }

                var definition = clr.GetGenericTypeDefinition();
                if (definition != typeof(ListSlice<>) &&
                    !(type.Kind == BloodTypeKind.Function && definition.Namespace == "System"
                      && (definition.Name.StartsWith("Func`", StringComparison.Ordinal)
                          || definition.Name.StartsWith("Action`", StringComparison.Ordinal))))
                {
                    return module.ImportReference(clr);
                }

                var instance = new GenericInstanceType(module.ImportReference(definition));
                foreach (var arg in type.Args.Take(definition.GetGenericArguments().Length))
                {
                    instance.GenericArguments.Add(GetTypeArgumentReference(module, arg, userTypes));
                }
                return instance;
            }
            default:
                return module.TypeSystem.Object;
        }
    }

    public static TypeReference GetTypeArgumentReference(
        ModuleDefinition module,
        BloodType type,
        IReadOnlyDictionary<string, TypeDefinition> userTypes) =>
        type.Kind == BloodTypeKind.Unit
            ? module.ImportReference(typeof(Blood.Runtime.UnitValue))
            : GetTypeReference(module, type, userTypes);

    public static bool CanConvert(BloodType from, BloodType to)
    {
        if (to.Kind == BloodTypeKind.Any || to.Kind == BloodTypeKind.Unit)
        {
            return true;
        }

        if (from.Kind == to.Kind && from.Name == to.Name)
        {
            if (from.Kind is BloodTypeKind.Vec or BloodTypeKind.Option or BloodTypeKind.Result)
            {
                if (from.Args.Count != to.Args.Count)
                {
                    return false;
                }

                for (var i = 0; i < from.Args.Count; i++)
                {
                    if (!CanConvert(from.Args[i], to.Args[i]))
                    {
                        return false;
                    }
                }

                return true;
            }

            if (from.Kind == BloodTypeKind.Array)
            {
                return from.Element is not null && to.Element is not null && CanConvert(from.Element, to.Element);
            }

            return true;
        }

        if (from.IsNumeric && to.IsNumeric)
        {
            return true;
        }

        if (to.Kind == BloodTypeKind.Dotnet && to.ClrType is not null)
        {
            if (from.ClrType is not null)
            {
                return to.ClrType.IsAssignableFrom(from.ClrType) || to.ClrType == typeof(object);
            }

            return true;
        }

        if (from.Kind == BloodTypeKind.Dotnet && from.ClrType is not null)
        {
            if (to.Kind == BloodTypeKind.Dotnet && to.ClrType is not null)
            {
                return to.ClrType.IsAssignableFrom(from.ClrType);
            }

            if (to.Kind == BloodTypeKind.Any)
            {
                return true;
            }
        }

        if (to.Kind == BloodTypeKind.Any)
        {
            return true;
        }

        return false;
    }

    public static BloodType CommonNumeric(BloodType left, BloodType right)
    {
        if (left.IsFloat || right.IsFloat)
        {
            return left.Kind == BloodTypeKind.F64 || right.Kind == BloodTypeKind.F64
                ? BloodType.F64
                : BloodType.F32;
        }

        var width = Math.Max(NumericWidth(left), NumericWidth(right));
        var anySigned = left.IsSignedInteger || right.IsSignedInteger;
        var anyUnsigned = !left.IsSignedInteger || !right.IsSignedInteger;
        return width switch
        {
            8 => anyUnsigned && !anySigned ? BloodType.U8 : BloodType.I8,
            16 => anyUnsigned && !anySigned ? BloodType.U16 : BloodType.I16,
            32 => anyUnsigned && !anySigned ? BloodType.U32 : BloodType.I32,
            _ => anyUnsigned && !anySigned ? BloodType.U64 : BloodType.I64,
        };
    }

    private static int NumericWidth(BloodType type) => type.Kind switch
    {
        BloodTypeKind.I8 or BloodTypeKind.U8 => 8,
        BloodTypeKind.I16 or BloodTypeKind.U16 or BloodTypeKind.F16 => 16,
        BloodTypeKind.I32 or BloodTypeKind.U32 or BloodTypeKind.F32 => 32,
        _ => 64,
    };
}
