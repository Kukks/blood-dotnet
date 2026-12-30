using Blood.Runtime;
using Mono.Cecil.Cil;

namespace Blood.Dotnet;

internal sealed partial class ManagedCompiler
{
    private static bool TryInferSaturatingBuiltin(string name, CallExpr call, out BloodType result) =>
        TryResolveSaturatingBuiltin(name, call, out result, out _);

    private bool TryEmitSaturatingBuiltin(string name, CallExpr call, MethodContext context, out BloodType result)
    {
        if (!TryResolveSaturatingBuiltin(name, call, out result, out var helper))
        {
            return false;
        }

        EmitSaturatingOperation(call.Arguments[0], call.Arguments[1], result, helper, context);
        return true;
    }

    private static bool TryInferSaturatingMethod(
        BloodType receiverType, string methodName, CallExpr call, out BloodType result) =>
        TryResolveSaturatingOperation(receiverType, methodName, call, 1, out result, out _);

    private bool TryEmitSaturatingMethod(
        BloodType receiverType, string methodName, CallExpr call, MethodContext context, out BloodType result)
    {
        if (!TryResolveSaturatingOperation(receiverType, methodName, call, 1, out result, out var helper))
        {
            return false;
        }

        EmitSaturatingOperation(call.Target, call.Arguments[0], result, helper, context);
        return true;
    }

    private static bool TryResolveSaturatingBuiltin(
        string name, CallExpr call, out BloodType result, out string helper)
    {
        const string prefix = "std.";
        if (name.StartsWith(prefix, StringComparison.Ordinal))
        {
            var dot = name.IndexOf('.', prefix.Length);
            if (dot > prefix.Length && TypeSystem.TryPrimitive(name[prefix.Length..dot], out var type))
            {
                return TryResolveSaturatingOperation(type, name[(dot + 1)..], call, 2, out result, out helper);
            }
        }

        result = BloodType.Unit;
        helper = "";
        return false;
    }

    private static bool TryResolveSaturatingOperation(
        BloodType type, string operation, CallExpr call, int arity, out BloodType result, out string helper)
    {
        result = BloodType.Unit;
        helper = "";
        if (type.Kind is < BloodTypeKind.I8 or > BloodTypeKind.U64)
        {
            return false;
        }

        helper = operation switch
        {
            "saturating_add" => nameof(Numeric.SaturatingAdd),
            "saturating_mul" => nameof(Numeric.SaturatingMul),
            "saturating_sub" when type.Kind is BloodTypeKind.I32 or BloodTypeKind.I64
                or BloodTypeKind.U32 or BloodTypeKind.U64 => nameof(Numeric.SaturatingSub),
            _ => "",
        };
        if (helper.Length == 0)
        {
            return false;
        }

        RequireScalarArity(operation, call.Arguments.Count, arity);
        if (call.TypeArguments.Count != 0)
        {
            throw new InvalidOperationException($"`{operation}` does not accept type arguments");
        }

        result = type;
        return true;
    }

    private void EmitSaturatingOperation(Expr left, Expr right, BloodType type, string helper, MethodContext context)
    {
        EmitScalarArgument(left, type, context);
        if (ExprContainsExceptionRegion(right))
        {
            var leftTemp = NewTemp(type, context);
            var rightTemp = NewTemp(type, context);
            context.IL.Emit(OpCodes.Stloc, leftTemp);
            EmitScalarArgument(right, type, context);
            context.IL.Emit(OpCodes.Stloc, rightTemp);
            context.IL.Emit(OpCodes.Ldloc, leftTemp);
            context.IL.Emit(OpCodes.Ldloc, rightTemp);
        }
        else
        {
            EmitScalarArgument(right, type, context);
        }

        var clr = type.ClrType!;
        context.IL.Emit(OpCodes.Call, _module.ImportReference(ScalarRuntimeMethod(typeof(Numeric), helper, clr, clr)));
    }
}
