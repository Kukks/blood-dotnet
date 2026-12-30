using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Blood.Dotnet;

internal sealed class FrameworkImporterProvider : IReflectionImporterProvider
{
    public IReflectionImporter GetReflectionImporter(ModuleDefinition module) => new Importer(module);

    private sealed class Importer(ModuleDefinition module) : DefaultReflectionImporter(module)
    {
        private static readonly System.Reflection.Assembly[] Contracts =
        [
            System.Reflection.Assembly.Load("System.Runtime"),
            System.Reflection.Assembly.Load("System.Collections"),
        ];

        protected override IMetadataScope ImportScope(Type type)
        {
            // SDK consumers reference the public contracts, not System.Private.CoreLib.
            if (type.Assembly == typeof(object).Assembly && type.FullName is { } name)
            {
                foreach (var contract in Contracts)
                {
                    if (contract.GetType(name) == type)
                    {
                        return ImportReference(contract.GetName());
                    }
                }
            }
            return base.ImportScope(type);
        }
    }
}

internal static class CecilCompat
{
    private sealed class BlockState
    {
        public required Instruction TryStart { get; init; }
        public required Instruction End { get; init; }
        public ExceptionHandler? CurrentHandler { get; set; }
    }

    private static readonly ConditionalWeakTable<ILProcessor, Stack<BlockState>> States = new();

    private static Stack<BlockState> StackFor(ILProcessor il) => States.GetOrCreateValue(il);

    public static void BeginExceptionBlock(this ILProcessor il)
    {
        var tryStart = il.Create(OpCodes.Nop);
        il.Append(tryStart);
        StackFor(il).Push(new BlockState
        {
            TryStart = tryStart,
            End = il.Create(OpCodes.Nop),
        });
    }

    public static void BeginCatchBlock(this ILProcessor il, TypeReference catchType)
    {
        var stack = StackFor(il);
        if (stack.Count == 0)
        {
            throw new InvalidOperationException("catch without try");
        }

        var state = stack.Peek();
        if (state.CurrentHandler is not null)
        {
            throw new InvalidOperationException("only one catch block is supported per try");
        }

        il.Emit(OpCodes.Leave, state.End);
        var handlerStart = il.Create(OpCodes.Nop);
        il.Append(handlerStart);
        var handler = new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = state.TryStart,
            TryEnd = handlerStart,
            HandlerStart = handlerStart,
            CatchType = catchType,
        };
        il.Body.ExceptionHandlers.Add(handler);
        state.CurrentHandler = handler;
    }

    public static void BeginFinallyBlock(this ILProcessor il)
    {
        var stack = StackFor(il);
        if (stack.Count == 0)
        {
            throw new InvalidOperationException("finally without try");
        }

        var state = stack.Peek();
        if (state.CurrentHandler?.HandlerType == ExceptionHandlerType.Finally)
        {
            throw new InvalidOperationException("duplicate finally block");
        }

        il.Emit(OpCodes.Leave, state.End);
        var handlerStart = il.Create(OpCodes.Nop);
        il.Append(handlerStart);
        if (state.CurrentHandler is { } catchHandler)
        {
            catchHandler.HandlerEnd = handlerStart;
        }

        var finallyHandler = new ExceptionHandler(ExceptionHandlerType.Finally)
        {
            TryStart = state.TryStart,
            TryEnd = handlerStart,
            HandlerStart = handlerStart,
        };
        il.Body.ExceptionHandlers.Add(finallyHandler);
        state.CurrentHandler = finallyHandler;
    }

    public static void EndExceptionBlock(this ILProcessor il)
    {
        var stack = StackFor(il);
        if (stack.Count == 0)
        {
            throw new InvalidOperationException("end of exception block without begin");
        }

        var state = stack.Pop();
        var handler = state.CurrentHandler;
        if (handler is null)
        {
            il.Emit(OpCodes.Leave, state.End);
            il.Append(state.End);
            return;
        }

        if (handler.HandlerType == ExceptionHandlerType.Finally)
        {
            il.Emit(OpCodes.Endfinally);
        }
        else
        {
            il.Emit(OpCodes.Leave, state.End);
        }

        il.Append(state.End);
        handler.HandlerEnd = state.End;
    }
}
