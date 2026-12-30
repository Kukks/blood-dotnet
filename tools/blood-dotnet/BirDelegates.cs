using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MethodAttributes = System.Reflection.MethodAttributes;
using MethodImplAttributes = System.Reflection.MethodImplAttributes;

namespace Blood.Dotnet;

internal sealed class BirDelegates(ModuleDefinition module, IReadOnlyList<string> references)
{
    private DotnetResolver? _resolver;

    public TypeReference Delegate(TypeReference[] args, TypeReference result)
    {
        if (args.Length > 16)
            throw new InvalidOperationException("BIR delegate has more than 16 parameters");

        var action = result.MetadataType == MetadataType.Void;
        if (action && args.Length == 0) return module.ImportReference(typeof(Action));

        var arity = args.Length + (action ? 0 : 1);
        var name = action ? "System.Action" : "System.Func";
        var openType = typeof(Action).Assembly.GetType($"{name}`{arity}", throwOnError: true)!;
        var closed = new GenericInstanceType(module.ImportReference(openType));
        foreach (var arg in args) closed.GenericArguments.Add(arg);
        if (!action) closed.GenericArguments.Add(result);
        return closed;
    }

    public MethodReference Invoke(TypeReference delegateType)
    {
        var open = OpenDelegate(delegateType);
        return CloseMember(module.ImportReference(open.GetMethod("Invoke")!), delegateType);
    }

    public void Bind(ILProcessor il, TypeReference delegateType, string target)
    {
        var separator = target.LastIndexOf('.');
        if (separator <= 0 || separator == target.Length - 1)
            throw new InvalidOperationException($"expected a qualified .NET method name, got {target}");

        var open = OpenDelegate(delegateType);
        var args = delegateType is GenericInstanceType closed
            ? closed.GenericArguments.ToArray()
            : [];
        var count = open.GetMethod("Invoke")!.GetParameters().Length;
        var result = count == args.Length ? module.TypeSystem.Void : args[count];
        var owner = (_resolver ??= new DotnetResolver(references)).ResolveType(target[..separator]);
        var name = target[(separator + 1)..];
        if (!owner.IsVisible)
            throw new InvalidOperationException($"inaccessible .NET delegate target type {owner}");

        var candidates = owner.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(m => m.Name == name && IsManaged(m) && Matches(result, m.ReturnType))
            .Where(m => MatchesParameters(m.GetParameters(), args.AsSpan(0, count)))
            .ToArray();

        if (candidates.Length != 1)
            throw new InvalidOperationException($"expected one public static managed method matching {delegateType.FullName} at {target}, found {candidates.Length}");

        var ctor = open.GetConstructor([typeof(object), typeof(IntPtr)])!;
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Ldftn, module.ImportReference(candidates[0]));
        il.Emit(OpCodes.Newobj, CloseMember(module.ImportReference(ctor), delegateType));
    }

    private static bool IsManaged(MethodInfo method)
    {
        var impl = method.MethodImplementationFlags;
        return !method.ContainsGenericParameters && !method.IsAbstract
            && (method.Attributes & MethodAttributes.PinvokeImpl) == 0
            && (impl & MethodImplAttributes.ManagedMask) == MethodImplAttributes.Managed
            && (impl & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.Native;
    }

    private bool MatchesParameters(ParameterInfo[] parameters, ReadOnlySpan<TypeReference> args)
    {
        if (parameters.Length != args.Length) return false;
        for (var i = 0; i < args.Length; i++)
            if (!Matches(args[i], parameters[i].ParameterType)) return false;
        return true;
    }

    private bool Matches(TypeReference expected, Type actual)
    {
        if (expected is GenericInstanceType generic)
        {
            if (!actual.IsConstructedGenericType || !Matches(generic.ElementType, actual.GetGenericTypeDefinition()))
                return false;

            var args = actual.GetGenericArguments();
            return generic.GenericArguments.Count == args.Length
                && generic.GenericArguments.Select((arg, i) => Matches(arg, args[i])).All(match => match);
        }

        if (expected is ArrayType array)
            return actual.IsArray && actual.GetArrayRank() == array.Rank
                && actual.IsSZArray == array.IsVector && Matches(array.ElementType, actual.GetElementType()!);

        if (expected is ByReferenceType reference)
            return actual.IsByRef && Matches(reference.ElementType, actual.GetElementType()!);

        var imported = module.ImportReference(actual);
        if (expected.IsPrimitive || expected.MetadataType is MetadataType.Void or MetadataType.String or MetadataType.Object)
            return expected.MetadataType == imported.MetadataType;
        return expected.FullName == imported.FullName && expected.Scope?.Name == imported.Scope?.Name;
    }

    private static Type OpenDelegate(TypeReference delegateType)
    {
        var name = delegateType.GetElementType().FullName;
        if (name != "System.Action" && !name.StartsWith("System.Action`", StringComparison.Ordinal)
            && !name.StartsWith("System.Func`", StringComparison.Ordinal))
            throw new InvalidOperationException($"unsupported BIR delegate type {delegateType.FullName}");

        return typeof(Action).Assembly.GetType(name, throwOnError: true)!;
    }

    private static MethodReference CloseMember(MethodReference open, TypeReference owner)
    {
        var member = new MethodReference(open.Name, open.ReturnType, owner)
        {
            HasThis = open.HasThis,
            ExplicitThis = open.ExplicitThis,
            CallingConvention = open.CallingConvention,
        };
        foreach (var parameter in open.Parameters)
            member.Parameters.Add(new ParameterDefinition(parameter.ParameterType));
        return member;
    }
}
