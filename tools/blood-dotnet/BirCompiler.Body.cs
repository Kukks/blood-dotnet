using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Blood.Dotnet;

internal sealed partial class BirCompiler
{
    private sealed class Body(BirCompiler compiler, BirFunction f)
    {
        private readonly MethodDefinition method = compiler.methods[f.Id];
        private readonly Dictionary<int, ParameterDefinition> inout = [];
        private readonly Dictionary<int, Instruction> labels = f.Blocks.ToDictionary(b => b.Id, _ => Instruction.Create(OpCodes.Nop));
        private ILProcessor il = null!;
        private VariableDefinition[] regs = [];
        private VariableDefinition[] slots = [];

        private VariableDefinition Local(TypeReference type)
        {
            var local = new VariableDefinition(type);
            method.Body.Variables.Add(local);
            return local;
        }

        public void Emit()
        {
            il = method.Body.GetILProcessor();
            method.Body.InitLocals = true;
            slots = f.Slots.Select(s => Local(compiler.Storage(s))).ToArray();
            regs = f.Registers.Select(t => Local(compiler.Storage(t))).ToArray();
            foreach (var (param, argument) in f.Params.Zip(method.Parameters))
            {
                if (param.Convention == 1) inout.Add(param.Slot, argument);
                else
                {
                    il.Emit(OpCodes.Ldarg, argument);
                    il.Emit(OpCodes.Stloc, slots[param.Slot]);
                }
            }
            foreach (var block in f.Blocks)
            {
                il.Append(labels[block.Id]);
                foreach (var inst in block.Instructions)
                {
                    var r = new BirReader(inst.Payload);
                    r.Int();
                    try
                    {
                        EmitInst(inst.Op, r);
                        r.End();
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException)
                    {
                        throw new InvalidOperationException($"{compiler.Name(f.Id)}, block {block.Id}, {inst.Op}: {ex.Message}", ex);
                    }
                }
                Terminate(new BirReader(block.Terminator));
            }
        }

        private void Load(int reg) => il.Emit(OpCodes.Ldloc, regs[reg]);
        private void Save(int reg) => il.Emit(OpCodes.Stloc, regs[reg]);

        private TypeReference SlotAddress(int slot)
        {
            if (inout.TryGetValue(slot, out var param)) il.Emit(OpCodes.Ldarg, param);
            else il.Emit(OpCodes.Ldloca, slots[slot]);
            return slots[slot].VariableType;
        }

        private TypeReference Address(BirReader r, int? slot = null)
        {
            int root = slot ?? r.Int();
            int count = r.Int();
            TypeReference type;
            if (slots[root].VariableType is ByReferenceType byref)
            {
                if (count == 0 || r.Int() != 3)
                    throw new InvalidOperationException("expected dereference of a borrowed slot");
                r.Int();
                r.Bool();
                il.Emit(OpCodes.Ldloc, slots[root]);
                type = byref.ElementType;
                count--;
            }
            else type = SlotAddress(root);
            for (; count > 0; count--)
            {
                int kind = r.Int();
                if (kind is 0 or 1)
                {
                    int variant = kind == 0 ? r.Int() : -1;
                    var field = compiler.Field(type, variant, r.Int());
                    r.Int();
                    il.Emit(OpCodes.Ldflda, field);
                    type = field.FieldType;
                    continue;
                }

                if (kind == 2)
                {
                    int index = r.Int();
                    var elem = compiler.TypeOf(r.Int());
                    ReadBounds(r);
                    il.Emit(OpCodes.Ldobj, type);
                    Load(index);
                    if (type is ArrayType)
                    {
                        il.Emit(OpCodes.Ldelema, elem);
                    }
                    else if (IsRuntimeGeneric(type, "Blood.Runtime.Slice`1"))
                    {
                        il.Emit(OpCodes.Callvirt, compiler.Member(type, typeof(Blood.Runtime.Slice<>), nameof(Blood.Runtime.Slice<object>.At)));
                    }
                    else if (IsRuntimeGeneric(type, "Blood.Runtime.Buffer`1"))
                    {
                        il.Emit(OpCodes.Callvirt, compiler.Member(type, typeof(Blood.Runtime.Buffer<>), nameof(Blood.Runtime.Buffer<object>.At)));
                    }
                    else
                    {
                        throw new InvalidOperationException($"cannot index place of type {type.FullName}");
                    }

                    type = elem;
                    continue;
                }

                if (kind == 3)
                {
                    var elem = compiler.TypeOf(r.Int());
                    r.Bool();
                    il.Emit(OpCodes.Ldobj, elem);
                    type = elem;
                    continue;
                }

                if (kind == 4)
                {
                    var field = compiler.Field(type, -1, r.Int());
                    r.Int();
                    il.Emit(OpCodes.Ldflda, field);
                    type = field.FieldType;
                    continue;
                }

                throw new InvalidOperationException($"unsupported place projection {kind}");
            }
            return type;
        }

        private static bool IsRuntimeGeneric(TypeReference type, string openName) =>
            type is GenericInstanceType generic && generic.ElementType.FullName == openName;

        private static void ReadBounds(BirReader r)
        {
            var tag = r.Int();
            if (tag == 2) r.Bits();
            else if (tag is not (0 or 1)) throw new InvalidDataException($"invalid BIR bounds {tag}");
        }

        private void Arguments(BirReader r)
        {
            for (int n = r.Int(); n > 0; n--)
            {
                switch (r.Int())
                {
                    case 0:
                        Load(r.Int());
                        if (r.Int() == 1) throw new InvalidOperationException("expected place for mutable argument");
                        break;
                    case 1:
                        var type = Address(r);
                        if (r.Int() != 1) il.Emit(OpCodes.Ldobj, type);
                        break;
                    default: throw new InvalidDataException("bad call argument");
                }
            }
        }

        private void Construct(int dst, int def, int variant, int[] args)
        {
            var type = (TypeDefinition)regs[dst].VariableType;
            il.Emit(OpCodes.Ldloca, regs[dst]);
            il.Emit(OpCodes.Initobj, type);
            if (variant >= 0)
            {
                il.Emit(OpCodes.Ldloca, regs[dst]);
                il.Emit(OpCodes.Ldc_I4, variant);
                il.Emit(OpCodes.Stfld, type.Fields[0]);
            }
            var fields = compiler.fields[(def, variant)];
            if (args.Length != fields.Length) throw new InvalidDataException("wrong field count");
            for (int i = 0; i < fields.Length; i++)
            {
                il.Emit(OpCodes.Ldloca, regs[dst]);
                Load(args[i]);
                il.Emit(OpCodes.Stfld, fields[i]);
            }
        }

        private TypeReference BufferAtPlace(BirReader r)
        {
            var type = Address(r);
            if (type is not GenericInstanceType { GenericArguments.Count: 1 })
                throw new InvalidOperationException($"expected buffer place, found {type.FullName}");
            il.Emit(OpCodes.Ldobj, type);
            return type;
        }

        private void BufferOp(string op, int dst, BirReader r)
        {
            switch (op)
            {
                case "BufNew":
                {
                    var elem = compiler.TypeOf(r.Int());
                    var buffer = compiler.ClosedGeneric(typeof(Blood.Runtime.Buffer<>), elem);
                    var ctor = new MethodReference(".ctor", compiler.module.TypeSystem.Void, buffer) { HasThis = true };
                    il.Emit(OpCodes.Newobj, ctor);
                    Save(dst);
                    return;
                }
                case "BufFilled":
                {
                    var count = r.Int();
                    var elem = compiler.TypeOf(r.Int());
                    var value = r.Int();
                    var buffer = compiler.ClosedGeneric(typeof(Blood.Runtime.Buffer<>), elem);
                    Load(count);
                    Load(value);
                    var method = compiler.StaticMethod(buffer, typeof(Blood.Runtime.Buffer<>), nameof(Blood.Runtime.Buffer<object>.Filled));
                    il.Emit(OpCodes.Call, method);
                    Save(dst);
                    return;
                }
                case "BufLen":
                    if (r.Int() != 0) throw new InvalidOperationException("constant buffer source is unsupported");
                    var lenBuffer = BufferAtPlace(r);
                    il.Emit(OpCodes.Callvirt, compiler.BufferMethod(lenBuffer, nameof(Blood.Runtime.Buffer<object>.Len)));
                    Save(dst);
                    return;
                case "BufGet":
                    if (r.Int() != 0) throw new InvalidOperationException("constant buffer source is unsupported");
                    var getBuffer = BufferAtPlace(r);
                    var getIndex = r.Int();
                    r.Int();
                    var take = r.Bool();
                    Load(getIndex);
                    il.Emit(OpCodes.Callvirt, compiler.BufferMethod(getBuffer,
                        take ? nameof(Blood.Runtime.Buffer<object>.Take) : nameof(Blood.Runtime.Buffer<object>.Get)));
                    Save(dst);
                    return;
                case "BufPop":
                    var popBuffer = BufferAtPlace(r);
                    r.Int();
                    il.Emit(OpCodes.Callvirt, compiler.BufferMethod(popBuffer, nameof(Blood.Runtime.Buffer<object>.Pop)));
                    Save(dst);
                    return;
                case "BufSet":
                    var setBuffer = BufferAtPlace(r);
                    var setIndex = r.Int();
                    var setValue = r.Int();
                    r.Int();
                    r.Bool();
                    Load(setIndex);
                    Load(setValue);
                    il.Emit(OpCodes.Callvirt, compiler.BufferMethod(setBuffer, nameof(Blood.Runtime.Buffer<object>.Set)));
                    return;
                case "BufPush":
                    var pushBuffer = BufferAtPlace(r);
                    Load(r.Int());
                    il.Emit(OpCodes.Callvirt, compiler.BufferMethod(pushBuffer, nameof(Blood.Runtime.Buffer<object>.Push)));
                    return;
                case "BufTruncate":
                    var truncateBuffer = BufferAtPlace(r);
                    Load(r.Int());
                    il.Emit(OpCodes.Callvirt, compiler.BufferMethod(truncateBuffer, nameof(Blood.Runtime.Buffer<object>.Truncate)));
                    return;
                case "BufDropFrom":
                    var dropBuffer = BufferAtPlace(r);
                    Load(r.Int());
                    il.Emit(OpCodes.Callvirt, compiler.BufferMethod(dropBuffer, nameof(Blood.Runtime.Buffer<object>.DropFrom)));
                    return;
                case "BufStrView":
                {
                    var strBuffer = BufferAtPlace(r);
                    var from = r.Int();
                    var to = r.Int();
                    ReadBounds(r);
                    Load(from);
                    Load(to);
                    il.Emit(OpCodes.Call,
                        method.Module.ImportReference(typeof(Blood.Runtime.ManagedSupport).GetMethod(
                            nameof(Blood.Runtime.ManagedSupport.BufferUtf8String))!));
                    Save(dst);
                    return;
                }
                case "BufSlice":
                {
                    var elem = compiler.TypeOf(r.Int());
                    var sliceBuffer = BufferAtPlace(r);
                    var start = r.Int();
                    var end = r.Int();
                    r.Bool();
                    ReadBounds(r);
                    Load(start);
                    Load(end);
                    il.Emit(OpCodes.Callvirt, compiler.BufferMethod(sliceBuffer, nameof(Blood.Runtime.Buffer<object>.Slice)));
                    Save(dst);
                    return;
                }
                case "BufIntoStr":
                {
                    var src = r.Int();
                    var len = r.Int();
                    ReadBounds(r);
                    Load(src);
                    Load(len);
                    il.Emit(OpCodes.Call,
                        method.Module.ImportReference(typeof(Blood.Runtime.ManagedSupport).GetMethod(
                            nameof(Blood.Runtime.ManagedSupport.BufferStringPrefix))!));
                    Save(dst);
                    return;
                }
                case "BufCopyBytes":
                {
                    var target = BufferAtPlace(r);
                    var at = r.Int();
                    var sourceTag = r.Int();
                    var source = sourceTag == 1 ? r.Int() : -1;
                    var from = r.Int();
                    var count = r.Int();
                    ReadBounds(r);
                    if (target is not GenericInstanceType { GenericArguments.Count: 1 } targetGeneric)
                        throw new InvalidOperationException($"expected buffer place, found {target.FullName}");
                    Load(at);
                    if (source < 0)
                    {
                        Load(from);
                        Load(count);
                        il.Emit(OpCodes.Call, GenericSupportMethod("CopyWithin", targetGeneric.GenericArguments[0]));
                        return;
                    }

                    var sourceType = regs[source].VariableType;
                    Load(source);
                    Load(from);
                    Load(count);
                    if (sourceType.FullName == "System.String")
                    {
                        il.Emit(OpCodes.Call,
                            method.Module.ImportReference(typeof(Blood.Runtime.ManagedSupport).GetMethod(
                                nameof(Blood.Runtime.ManagedSupport.CopyFromString))!));
                    }
                    else if (IsRuntimeGeneric(sourceType, "Blood.Runtime.Slice`1"))
                    {
                        il.Emit(OpCodes.Call, GenericSupportMethod("CopyFromSlice",
                            ((GenericInstanceType)sourceType).GenericArguments[0]));
                    }
                    else if (IsRuntimeGeneric(sourceType, "Blood.Runtime.Buffer`1"))
                    {
                        il.Emit(OpCodes.Call, GenericSupportMethod("CopyFromBuffer",
                            ((GenericInstanceType)sourceType).GenericArguments[0]));
                    }
                    else if (sourceType is ArrayType sourceArray)
                    {
                        il.Emit(OpCodes.Call, GenericSupportMethod("CopyFromArray", sourceArray.ElementType));
                    }
                    else
                    {
                        throw new InvalidOperationException($"unsupported buffer copy source {sourceType.FullName}");
                    }
                    return;
                }
                case "BufGrowU8":
                {
                    var growBuffer = BufferAtPlace(r);
                    r.Int();
                    var newCap = r.Int();
                    ReadBounds(r);
                    Load(newCap);
                    il.Emit(OpCodes.Callvirt, compiler.BufferMethod(growBuffer, nameof(Blood.Runtime.Buffer<object>.EnsureCapacity)));
                    return;
                }
                default:
                    throw new InvalidOperationException($"unsupported buffer op {op}");
            }
        }

        private MethodReference GenericSupportMethod(string name, TypeReference element)
        {
            var open = method.Module.ImportReference(typeof(Blood.Runtime.ManagedSupport).GetMethod(name)!);
            var closed = new GenericInstanceMethod(open);
            closed.GenericArguments.Add(element);
            return closed;
        }

        private void EmitInst(string op, BirReader r)
        {
            switch (op)
            {
                case "ContractBegin": case "ContractEnd": return;
                case "UnwindBegin":
                {
                    var unwindDst = r.Int();
                    il.Emit(OpCodes.Call, method.Module.ImportReference(
                        typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.UnwindBegin))!));
                    Save(unwindDst);
                    return;
                }
                case "UnwindEnd":
                    Load(r.Int());
                    il.Emit(OpCodes.Call, method.Module.ImportReference(
                        typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.UnwindEnd))!));
                    return;
                case "StorePlace":
                    var slotId = r.Int();
                    if (slots[slotId].VariableType is ByReferenceType)
                    {
                        if (r.Int() != 0) throw new InvalidOperationException("writes through a borrowed slot are unsupported");
                        Load(r.Int());
                        il.Emit(OpCodes.Stloc, slots[slotId]);
                        return;
                    }
                    var type = Address(r, slotId);
                    Load(r.Int());
                    il.Emit(OpCodes.Stobj, type);
                    return;
                case "DropSlot":
                    var slot = r.Int();
                    if (slots[slot].VariableType is not ByReferenceType)
                        il.Emit(OpCodes.Initobj, SlotAddress(slot));
                    return;
                case "StrPush":
                    var str = Address(r);
                    var pushed = r.Int();
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Ldobj, str);
                    Load(pushed);
                    var pushedType = regs[pushed].VariableType;
                    if (pushedType.MetadataType == MetadataType.String)
                    {
                        StringCall(nameof(string.Concat));
                    }
                    else if (pushedType.MetadataType == MetadataType.Byte)
                    {
                        il.Emit(OpCodes.Call, method.Module.ImportReference(
                            typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.AppendByte))!));
                    }
                    else
                    {
                        il.Emit(OpCodes.Call, method.Module.ImportReference(
                            typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.AppendChar))!));
                    }
                    il.Emit(OpCodes.Stobj, str);
                    return;
            }

            if (op == "CCall" || op.StartsWith("Rt", StringComparison.Ordinal))
                throw new InvalidOperationException("native operations cannot be emitted as managed calls");
            if (op.StartsWith("Buf", StringComparison.Ordinal))
            {
                if (op is "BufNew" or "BufFilled" or "BufLen" or "BufGet" or "BufPop"
                    or "BufSlice" or "BufStrView" or "BufIntoStr")
                {
                    int bufferDst = r.Int();
                    BufferOp(op, bufferDst, r);
                }
                else
                {
                    BufferOp(op, 0, r);
                }
                return;
            }
            int dst = r.Int();
            switch (op)
            {
                case "Const":
                    Literal(r, regs[dst].VariableType);
                    break;
                case "LoadConstDef":
                    int id = r.Int();
                    if (compiler.bir.Constants[id].Value is not int value)
                        throw new InvalidOperationException($"missing baked constant {id}");
                    Literal(new BirReader(compiler.bir.Baked[value]), regs[dst].VariableType);
                    break;
                case "Copy": Load(r.Int()); break;
                case "BlackBox": r.Int(); Load(r.Int()); break;
                case "Unary":
                    var unaryType = compiler.TypeOf(r.Int());
                    int unary = r.Int();
                    Load(r.Int());
                    BirScalars.Unary(il, unary, unaryType);
                    break;
                case "Binary":
                    var binaryType = compiler.TypeOf(r.Int());
                    int binary = r.Int();
                    Load(r.Int());
                    Load(r.Int());
                    BirScalars.Binary(il, binary, binaryType);
                    break;
                case "Cast":
                    var src = compiler.TypeOf(r.Int());
                    var dest = compiler.TypeOf(r.Int());
                    int cast = r.Int();
                    Load(r.Int());
                    BirScalars.Cast(il, cast, src, dest);
                    break;
                case "LoadPlace": il.Emit(OpCodes.Ldobj, Address(r)); break;
                case "LendPlace": Address(r); break;
                case "TakeSlot": il.Emit(OpCodes.Ldobj, SlotAddress(r.Int())); break;
                case "MakeStruct": Construct(dst, r.Int(), -1, r.Many(r.Int)); return;
                case "MakeTuple": Construct(dst, ~r.Int(), -1, r.Many(r.Int)); return;
                case "MakeEnum": Construct(dst, r.Int(), r.Int(), r.Many(r.Int)); return;
                case "ExtractField":
                    var parent = compiler.TypeOf(r.Int());
                    Load(r.Int());
                    il.Emit(OpCodes.Ldfld, compiler.Field(parent, -1, r.Int()));
                    break;
                case "ExtractEnumTag":
                    var enumType = compiler.definitions[r.Int()];
                    Load(r.Int());
                    il.Emit(OpCodes.Ldfld, enumType.Fields[0]);
                    break;
                case "ExtractEnumField":
                    var field = compiler.fields[(r.Int(), r.Int())][r.Int()];
                    Load(r.Int());
                    il.Emit(OpCodes.Ldfld, field);
                    break;
                case "Call":
                    var callee = compiler.Declare(r.Int());
                    Arguments(r);
                    il.Emit(OpCodes.Call, callee);
                    if (callee.ReturnType.MetadataType == MetadataType.Void) return;
                    break;
                case "CallFn":
                    int fn = r.Int();
                    Load(fn);
                    var invoke = compiler.delegates.Invoke(regs[fn].VariableType);
                    Arguments(r);
                    il.Emit(OpCodes.Callvirt, invoke);
                    if (invoke.ReturnType.MetadataType == MetadataType.Void) return;
                    break;
                case "StrConst": il.Emit(OpCodes.Ldstr, r.Text()); break;
                case "StrSlice":
                    Load(r.Int());
                    Load(r.Int());
                    Load(r.Int());
                    ReadBounds(r);
                    il.Emit(OpCodes.Call, method.Module.ImportReference(
                        typeof(Blood.Runtime.Helpers).GetMethod(nameof(Blood.Runtime.Helpers.SliceString))!));
                    break;
                case "StrByte":
                    Load(r.Int());
                    Load(r.Int());
                    ReadBounds(r);
                    il.Emit(OpCodes.Call, method.Module.ImportReference(
                        typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.StrByte))!));
                    break;
                case "StrFromChar":
                    Load(r.Int());
                    il.Emit(OpCodes.Conv_U4);
                    il.Emit(OpCodes.Call, method.Module.ImportReference(
                        typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.StrFromChar))!));
                    break;
                case "StrFromUtf8Unchecked":
                {
                    var utf8Src = r.Int();
                    Load(utf8Src);
                    var utf8SrcType = regs[utf8Src].VariableType;
                    var arg = IsRuntimeGeneric(utf8SrcType, "Blood.Runtime.Buffer`1")
                        ? typeof(Blood.Runtime.Buffer<>).MakeGenericType(typeof(byte))
                        : typeof(Blood.Runtime.Slice<>).MakeGenericType(typeof(byte));
                    il.Emit(OpCodes.Call, method.Module.ImportReference(
                        typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.Utf8String), [arg])!));
                    break;
                }
                case "StrEq": case "StrConcat":
                    Load(r.Int());
                    Load(r.Int());
                    StringCall(op == "StrEq" ? nameof(string.Equals) : nameof(string.Concat));
                    break;
                case "StrLen":
                    il.Emit(OpCodes.Call, method.Module.ImportReference(typeof(System.Text.Encoding).GetProperty("UTF8")!.GetMethod!));
                    Load(r.Int());
                    il.Emit(OpCodes.Callvirt, method.Module.ImportReference(typeof(System.Text.Encoding).GetMethod("GetByteCount", [typeof(string)])!));
                    il.Emit(OpCodes.Conv_U8);
                    break;
                case "SliceSub":
                {
                    var sliceElem = compiler.TypeOf(r.Int());
                    var sliceSrc = r.Int();
                    var sliceStart = r.Int();
                    var sliceEnd = r.Int();
                    ReadBounds(r);
                    var sliceSrcType = regs[sliceSrc].VariableType;
                    Load(sliceSrc);
                    Load(sliceStart);
                    Load(sliceEnd);
                    if (sliceSrcType.MetadataType == MetadataType.String)
                    {
                        il.Emit(OpCodes.Call, method.Module.ImportReference(
                            typeof(Blood.Runtime.ManagedSupport).GetMethod(nameof(Blood.Runtime.ManagedSupport.Utf8SliceSub))!));
                    }
                    else if (sliceSrcType is ArrayType)
                    {
                        il.Emit(OpCodes.Call, GenericSupportMethod("SliceSubArray", sliceElem));
                    }
                    else if (IsRuntimeGeneric(sliceSrcType, "Blood.Runtime.Slice`1"))
                    {
                        il.Emit(OpCodes.Call, GenericSupportMethod("SliceSub", sliceElem));
                    }
                    else if (IsRuntimeGeneric(sliceSrcType, "Blood.Runtime.Buffer`1"))
                    {
                        il.Emit(OpCodes.Call, GenericSupportMethod("BufferSlice", sliceElem));
                    }
                    else
                    {
                        throw new InvalidOperationException($"cannot slice {sliceSrcType.FullName}");
                    }
                    break;
                }
                case "SliceLen":
                {
                    var placeType = Address(r);
                    if (placeType.MetadataType == MetadataType.String)
                    {
                        il.Emit(OpCodes.Ldobj, placeType);
                        il.Emit(OpCodes.Call, method.Module.ImportReference(
                            typeof(System.Text.Encoding).GetProperty("UTF8")!.GetMethod!));
                        il.Emit(OpCodes.Ldobj, placeType);
                        il.Emit(OpCodes.Callvirt, method.Module.ImportReference(
                            typeof(System.Text.Encoding).GetMethod("GetByteCount", [typeof(string)])!));
                        il.Emit(OpCodes.Conv_U8);
                    }
                    else if (placeType is ArrayType)
                    {
                        il.Emit(OpCodes.Ldobj, placeType);
                        il.Emit(OpCodes.Ldlen);
                        il.Emit(OpCodes.Conv_U8);
                    }
                    else if (IsRuntimeGeneric(placeType, "Blood.Runtime.Slice`1"))
                    {
                        il.Emit(OpCodes.Ldobj, placeType);
                        il.Emit(OpCodes.Callvirt, compiler.Member(placeType, typeof(Blood.Runtime.Slice<>), nameof(Blood.Runtime.Slice<object>.Len)));
                    }
                    else if (IsRuntimeGeneric(placeType, "Blood.Runtime.Buffer`1"))
                    {
                        il.Emit(OpCodes.Ldobj, placeType);
                        il.Emit(OpCodes.Callvirt, compiler.BufferMethod(placeType, nameof(Blood.Runtime.Buffer<object>.Len)));
                    }
                    else
                    {
                        throw new InvalidOperationException($"cannot get slice length of {placeType.FullName}");
                    }
                    break;
                }
                case "MakeArrayRepeat":
                {
                    var repeatElem = compiler.TypeOf(r.Int());
                    var repeatLength = r.Int();
                    var repeatValue = r.Int();
                    Load(repeatValue);
                    Load(repeatLength);
                    il.Emit(OpCodes.Call, GenericSupportMethod("RepeatArray", repeatElem));
                    break;
                }
                case "LoadLe":
                {
                    var loadWide = r.Bool();
                    var loadSrc = r.Int();
                    var loadIndex = r.Int();
                    ReadBounds(r);
                    Load(loadSrc);
                    Load(loadIndex);
                    var loadSrcType = regs[loadSrc].VariableType;
                    var arg = IsRuntimeGeneric(loadSrcType, "Blood.Runtime.Buffer`1")
                        ? typeof(Blood.Runtime.Buffer<>).MakeGenericType(typeof(byte))
                        : typeof(Blood.Runtime.Slice<>).MakeGenericType(typeof(byte));
                    var name = loadWide ? nameof(Blood.Runtime.ManagedSupport.LoadU64Le) : nameof(Blood.Runtime.ManagedSupport.LoadU32Le);
                    il.Emit(OpCodes.Call, method.Module.ImportReference(
                        typeof(Blood.Runtime.ManagedSupport).GetMethod(name, [arg, typeof(ulong)])!));
                    break;
                }
                case "StoreLe":
                {
                    var storePlace = Address(r);
                    var storeWidth = r.Int();
                    var storeValue = r.Int();
                    var storeIndex = r.Int();
                    ReadBounds(r);
                    il.Emit(OpCodes.Ldobj, storePlace);
                    Load(storeIndex);
                    Load(storeValue);
                    var helper = storeWidth switch
                    {
                        0 => nameof(Blood.Runtime.ManagedSupport.StoreU16Le),
                        1 => nameof(Blood.Runtime.ManagedSupport.StoreU32Le),
                        2 => nameof(Blood.Runtime.ManagedSupport.StoreU64Le),
                        _ => throw new InvalidOperationException($"unsupported store width {storeWidth}"),
                    };
                    var arg = IsRuntimeGeneric(storePlace, "Blood.Runtime.Buffer`1")
                        ? typeof(Blood.Runtime.Buffer<>).MakeGenericType(typeof(byte))
                        : typeof(Blood.Runtime.Slice<>).MakeGenericType(typeof(byte));
                    var valueType = storeWidth switch
                    {
                        0 => typeof(ushort),
                        1 => typeof(uint),
                        _ => typeof(ulong),
                    };
                    il.Emit(OpCodes.Call, method.Module.ImportReference(
                        typeof(Blood.Runtime.ManagedSupport).GetMethod(helper, [arg, typeof(ulong), valueType])!));
                    break;
                }
                case "MathUnary":
                {
                    var mathScalar = compiler.Scalar(r.Int());
                    var mathOp = r.Int();
                    var mathSrc = r.Int();
                    Load(mathSrc);
                    var helper = mathOp switch
                    {
                        0 => nameof(Math.Sqrt),
                        1 => nameof(Math.Abs),
                        2 => nameof(Math.Floor),
                        3 => nameof(Math.Ceiling),
                        4 => nameof(Math.Truncate),
                        _ => throw new InvalidOperationException($"unsupported math op {mathOp}"),
                    };
                    var owner = mathScalar.MetadataType == MetadataType.Single ? typeof(MathF) : typeof(Math);
                    var param = owner == typeof(MathF) ? typeof(float) : typeof(double);
                    il.Emit(OpCodes.Call, method.Module.ImportReference(owner.GetMethod(helper, [param])!));
                    break;
                }
                case "CheckBounds":
                    SkipPlace(r);
                    r.Int();
                    break;
                default: throw new InvalidOperationException("unsupported BIR instruction");
            }
            Save(dst);
        }

        private static void SkipPlace(BirReader r)
        {
            r.Int();
            var count = r.Int();
            for (var i = 0; i < count; i++)
            {
                var kind = r.Int();
                switch (kind)
                {
                    case 0:
                        r.Int(); r.Int(); r.Int();
                        break;
                    case 1:
                        r.Int(); r.Int();
                        break;
                    case 2:
                        r.Int(); r.Int(); ReadBounds(r);
                        break;
                    case 3:
                        r.Int(); r.Bool();
                        break;
                    case 4:
                        r.Int(); r.Int();
                        break;
                    default:
                        throw new InvalidDataException($"unsupported BIR place projection {kind}");
                }
            }
        }

        private void StringCall(string name) =>
            il.Emit(OpCodes.Call, method.Module.ImportReference(typeof(string).GetMethod(name, [typeof(string), typeof(string)])!));

        private void Literal(BirReader r, TypeReference type)
        {
            switch (r.Int())
            {
                case 0: il.Emit(OpCodes.Ldc_I4_0); break;
                case 1: il.Emit(OpCodes.Ldc_I4, r.Bool() ? 1 : 0); break;
                case 2: r.Int(); BirScalars.Literal(il, type, r.Bits()); break;
                case 10: il.Emit(OpCodes.Ldstr, r.Text()); break;
                default: throw new InvalidOperationException("unsupported literal");
            }
        }

        private void Terminate(BirReader r)
        {
            switch (r.Int())
            {
                case 0: il.Emit(OpCodes.Br, labels[r.Int()]); break;
                case 1:
                    Load(r.Int());
                    il.Emit(OpCodes.Brtrue, labels[r.Int()]);
                    il.Emit(OpCodes.Br, labels[r.Int()]);
                    break;
                case 2:
                    int discr = r.Int();
                    var type = compiler.Scalar(r.Int());
                    for (int i = r.Int(); i > 0; i--)
                    {
                        Load(discr);
                        BirScalars.Literal(il, type, r.Bits());
                        il.Emit(OpCodes.Beq, labels[r.Int()]);
                    }
                    il.Emit(OpCodes.Br, labels[r.Int()]);
                    break;
                case 3:
                    if (method.ReturnType.MetadataType != MetadataType.Void) Load(r.Int());
                    il.Emit(OpCodes.Ret);
                    break;
                case 4:
                    il.Emit(OpCodes.Ldstr, $"Blood trap {r.Int()} in {compiler.Name(f.Id)}");
                    il.Emit(OpCodes.Newobj, method.Module.ImportReference(typeof(InvalidOperationException).GetConstructor([typeof(string)])!));
                    il.Emit(OpCodes.Throw);
                    break;
                default: throw new InvalidOperationException("unsupported BIR terminator");
            }
        }
    }
}
