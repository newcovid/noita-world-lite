// SPDX-License-Identifier: GPL-3.0-only
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class LuaVarargsCompatibility
{
    internal static void Apply(ModuleDefinition module, List<string> changed, List<string> added)
    {
        var value = module.GetType("MoonSharp.Interpreter.DynValue");
        var processor = module.GetType("MoonSharp.Interpreter.Execution.VM.Processor");
        var symbol = module.GetType("MoonSharp.Interpreter.SymbolRef");
        var dataType = module.GetType("MoonSharp.Interpreter.DataType");
        var tuple = new FieldDefinition("EmptyVarargs", FieldAttributes.Assembly | FieldAttributes.Static | FieldAttributes.InitOnly, value);
        value.Fields.Add(tuple);
        var initialize = value.Methods.Single(m => m.IsConstructor && m.IsStatic);
        var initializeIl = initialize.Body.GetILProcessor();
        var returnFromInitialize = initialize.Body.Instructions.Single(i => i.OpCode == OpCodes.Ret);
        void AppendInitialization(Instruction instruction) => initializeIl.InsertBefore(returnFromInitialize, instruction);
        AppendInitialization(Instruction.Create(OpCodes.Newobj, value.Methods.Single(m => m.IsConstructor && !m.IsStatic)));
        AppendInitialization(Instruction.Create(OpCodes.Dup));
        AppendInitialization(Instruction.Create(OpCodes.Ldc_I4_0));
        AppendInitialization(Instruction.Create(OpCodes.Newarr, value));
        AppendInitialization(Instruction.Create(OpCodes.Stfld, value.Fields.Single(f => f.Name == "m_Object")));
        AppendInitialization(Instruction.Create(OpCodes.Dup));
        AppendInitialization(Instruction.Create(OpCodes.Ldc_I4, Convert.ToInt32(dataType.Fields.Single(f => f.Name == "Tuple").Constant)));
        AppendInitialization(Instruction.Create(OpCodes.Stfld, value.Fields.Single(f => f.Name == "m_Type")));
        AppendInitialization(Instruction.Create(OpCodes.Call, value.Methods.Single(m => m.Name == "AsReadOnly")));
        AppendInitialization(Instruction.Create(OpCodes.Stsfld, tuple));
        changed.Add(initialize.FullName);

        var execArgs = processor.Methods.Single(m => m.Name == "ExecArgs");
        var missingNil = execArgs.Body.Instructions.Single(i => i.Operand is MethodReference m && m.DeclaringType.FullName == value.FullName && m.Name == "NewNil");
        var newNil = (MethodReference)missingNil.Operand;
        var stringEquals = (MethodReference)execArgs.Body.Instructions.Single(i => i.Operand is MethodReference m && m.DeclaringType.FullName == "System.String" && m.Name == "op_Equality").Operand;
        var missing = new MethodDefinition("MissingParameter", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, value);
        missing.Parameters.Add(new ParameterDefinition("symbol", ParameterAttributes.None, symbol));
        processor.Methods.Add(missing);
        var missingIl = missing.Body.GetILProcessor();
        var namedParameter = Instruction.Create(OpCodes.Call, newNil);
        missingIl.Emit(OpCodes.Ldarg_0);
        missingIl.Emit(OpCodes.Ldfld, symbol.Fields.Single(f => f.Name == "i_Name"));
        missingIl.Emit(OpCodes.Ldstr, "...");
        missingIl.Emit(OpCodes.Call, stringEquals);
        missingIl.Emit(OpCodes.Brfalse_S, namedParameter);
        missingIl.Emit(OpCodes.Ldsfld, tuple);
        missingIl.Emit(OpCodes.Ret);
        missingIl.Append(namedParameter);
        missingIl.Emit(OpCodes.Ret);
        added.Add(missing.FullName);

        // A missing named parameter stays nil. A missing variadic tail has zero values.
        execArgs.Body.GetILProcessor().InsertBefore(missingNil, Instruction.Create(OpCodes.Dup));
        missingNil.Operand = missing;
        changed.Add(execArgs.FullName);

        // Lua-to-Lua and Lua-to-CLR argument lists both expand a final tuple, including an empty one.
        var callArgs = processor.Methods.Single(m => m.Name == "CreateArgsListForFunctionCall");
        var oneValueFastPath = callArgs.Body.Instructions.Single(i => i.OpCode == OpCodes.Ble_S && i.Previous.OpCode == OpCodes.Ldc_I4_1);
        oneValueFastPath.OpCode = OpCodes.Beq_S;
        changed.Add(callArgs.FullName);

        // A sole empty tail yields no values. Guard the probe for a nested final tuple.
        var adjust = processor.Methods.Single(m => m.Name == "Internal_AdjustTuple");
        var hasNestedTuple = adjust.Body.Instructions.Single(i => i.OpCode == OpCodes.Bne_Un_S && i.Previous.OpCode == OpCodes.Ldc_I4_7);
        var returnArray = (Instruction)hasNestedTuple.Operand;
        var loadArrayForNestedCheck = adjust.Body.Instructions.Single(i =>
            i.Offset == 0xb2 && i.OpCode == OpCodes.Ldloc_0 && i.Previous.OpCode == OpCodes.Blt_S);
        var adjustIl = adjust.Body.GetILProcessor();
        adjustIl.InsertBefore(loadArrayForNestedCheck, Instruction.Create(OpCodes.Ldloc_0));
        adjustIl.InsertBefore(loadArrayForNestedCheck, Instruction.Create(OpCodes.Ldlen));
        adjustIl.InsertBefore(loadArrayForNestedCheck, Instruction.Create(OpCodes.Brfalse_S, returnArray));
        changed.Add(adjust.FullName);

        // An explicitly scalar tail, for example (...), is one nil value.
        var scalar = value.Methods.Single(m => m.Name == "ToScalar");
        var noValues = scalar.Body.Instructions.Single(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference m && m.Name == "get_Void");
        noValues.Operand = value.Methods.Single(m => m.Name == "get_Nil");
        changed.Add(scalar.FullName);
    }
}
