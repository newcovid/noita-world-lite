// SPDX-License-Identifier: GPL-3.0-only
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

if(args.Length!=2)throw new ArgumentException("input and output DLL paths required");
string input=Path.GetFullPath(args[0]),output=Path.GetFullPath(args[1]);
if(input.Equals(output,StringComparison.OrdinalIgnoreCase))throw new InvalidOperationException("Keep the pinned input separate");
if(typeof(ModuleDefinition).Assembly.GetName().Version!=new Version(0,11,6,0))throw new InvalidOperationException("Mono.Cecil 0.11.6 required");
if(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(input))).ToLowerInvariant()!="d1caf8c1a1cd7669b749d4cacdda88e949d5138b86e8ac3f73943abebd6e7e18")throw new InvalidDataException("Unexpected upstream DLL");
using var module=ModuleDefinition.ReadModule(input);
var stack=module.GetType("MoonSharp.Interpreter.DataStructs.FastStack`1")??throw new InvalidDataException("FastStack missing");
var storage=stack.Fields.Single(f=>f.Name=="m_Storage");
var head=stack.Fields.Single(f=>f.Name=="m_HeadIdx");
var ctor=stack.Methods.Single(m=>m.IsConstructor&&!m.IsStatic);
var self=((FieldReference)ctor.Body.Instructions.Single(i=>i.OpCode==OpCodes.Stfld).Operand).DeclaringType;
// Keep field and method references bound to FastStack<T>, including value-type instantiations.
FieldReference Field(FieldDefinition f)=>new(f.Name,f.FieldType,self);
var storageRef=Field(storage);var headRef=Field(head);
var limit=new FieldDefinition("m_MaxCapacity",FieldAttributes.Private|FieldAttributes.InitOnly,module.TypeSystem.Int32);stack.Fields.Add(limit);
var limitRef=Field(limit);
IEnumerable<TypeDefinition> Types(TypeDefinition t){yield return t;foreach(var n in t.NestedTypes)foreach(var x in Types(n))yield return x;}
var calls=module.Types.SelectMany(Types).SelectMany(t=>t.Methods).Where(m=>m.HasBody).SelectMany(m=>m.Body.Instructions)
    .Select(i=>i.Operand).OfType<MethodReference>().ToArray();
MethodReference MathMethod(string name)=>calls.First(m=>m.Name==name&&m.DeclaringType.FullName=="System.Math"&&m.Parameters.Count==2&&m.Parameters.All(p=>p.ParameterType.MetadataType==MetadataType.Int32));
var min=MathMethod("Min");var max=MathMethod("Max");
var arrayType=new TypeReference("System","Array",module,module.TypeSystem.Object.Scope);
var resizeDefinition=new MethodReference("Resize",module.TypeSystem.Void,arrayType){HasThis=false};
var resizeT=new GenericParameter("T",resizeDefinition);resizeDefinition.GenericParameters.Add(resizeT);
resizeDefinition.Parameters.Add(new ParameterDefinition(new ByReferenceType(new ArrayType(resizeT))));
resizeDefinition.Parameters.Add(new ParameterDefinition(module.TypeSystem.Int32));
var resize=new GenericInstanceMethod(resizeDefinition);resize.GenericArguments.Add(stack.GenericParameters[0]);
MethodDefinition NewMethod(string name){var m=new MethodDefinition(name,MethodAttributes.Private|MethodAttributes.HideBySig,module.TypeSystem.Void);m.Parameters.Add(new ParameterDefinition("required",ParameterAttributes.None,module.TypeSystem.Int32));stack.Methods.Add(m);return m;}
MethodReference OnSelf(MethodDefinition method){var r=new MethodReference(method.Name,method.ReturnType,self){HasThis=true};foreach(var p in method.Parameters)r.Parameters.Add(new ParameterDefinition(p.ParameterType));return r;}
var grow=NewMethod("GrowStorage");grow.ImplAttributes=MethodImplAttributes.NoInlining;
var ensure=NewMethod("EnsureStorage");ensure.ImplAttributes=MethodImplAttributes.AggressiveInlining;
// The common access path only checks the physical bound; allocation stays on a cold path.
var growRef=OnSelf(grow);var ensureRef=OnSelf(ensure);
var g=grow.Body.GetILProcessor();
g.Emit(OpCodes.Ldarg_0);g.Emit(OpCodes.Ldflda,storageRef);
g.Emit(OpCodes.Ldarg_0);g.Emit(OpCodes.Ldfld,limitRef);
g.Emit(OpCodes.Ldarg_1);
g.Emit(OpCodes.Ldarg_0);g.Emit(OpCodes.Ldfld,storageRef);g.Emit(OpCodes.Ldlen);g.Emit(OpCodes.Conv_I4);g.Emit(OpCodes.Ldc_I4_2);g.Emit(OpCodes.Mul);
g.Emit(OpCodes.Call,max);g.Emit(OpCodes.Call,min);g.Emit(OpCodes.Call,resize);g.Emit(OpCodes.Ret);
var e=ensure.Body.GetILProcessor();var done=e.Create(OpCodes.Ret);
e.Emit(OpCodes.Ldarg_1);e.Emit(OpCodes.Ldarg_0);e.Emit(OpCodes.Ldfld,storageRef);e.Emit(OpCodes.Ldlen);e.Emit(OpCodes.Conv_I4);e.Emit(OpCodes.Ble,done);
e.Emit(OpCodes.Ldarg_0);e.Emit(OpCodes.Ldfld,storageRef);e.Emit(OpCodes.Ldlen);e.Emit(OpCodes.Conv_I4);e.Emit(OpCodes.Ldarg_0);e.Emit(OpCodes.Ldfld,limitRef);e.Emit(OpCodes.Bge,done);
e.Emit(OpCodes.Ldarg_0);e.Emit(OpCodes.Ldarg_1);e.Emit(OpCodes.Call,growRef);e.Append(done);
var baseCtor=(MethodReference)ctor.Body.Instructions.Single(i=>i.OpCode==OpCodes.Call).Operand;
ctor.Body=new MethodBody(ctor);var c=ctor.Body.GetILProcessor();
c.Emit(OpCodes.Ldarg_0);c.Emit(OpCodes.Call,baseCtor);
c.Emit(OpCodes.Ldarg_0);c.Emit(OpCodes.Ldarg_1);c.Emit(OpCodes.Stfld,limitRef);
c.Emit(OpCodes.Ldarg_0);c.Emit(OpCodes.Ldarg_1);c.Emit(OpCodes.Ldc_I4,256);c.Emit(OpCodes.Call,min);c.Emit(OpCodes.Newarr,stack.GenericParameters[0]);c.Emit(OpCodes.Stfld,storageRef);c.Emit(OpCodes.Ret);
Instruction I(OpCode op)=>Instruction.Create(op);
Instruction F(OpCode op,FieldReference f)=>Instruction.Create(op,f);
Instruction M(OpCode op,MethodReference m)=>Instruction.Create(op,m);
void Prefix(MethodDefinition m,params Instruction[] instructions){var il=m.Body.GetILProcessor();var first=m.Body.Instructions[0];foreach(var i in instructions)il.InsertBefore(first,i);}
var changed=new List<string>{ctor.FullName};
foreach(var m in stack.Methods.ToArray()){
    if(m==ctor||m==ensure||m==grow)continue;
    if(m.Name is "get_Item" or "set_Item" || m.Name=="Zero"){
        // Zero(from,to) uses an inclusive upper bound in the upstream multi-pop path.
        var arg=m.Parameters[m.Name=="Zero"&&m.Parameters.Count==2?1:0];
        Prefix(m,I(OpCodes.Ldarg_0),Instruction.Create(OpCodes.Ldarg,arg),I(OpCodes.Ldc_I4_1),I(OpCodes.Add),M(OpCodes.Call,ensureRef));changed.Add(m.FullName);
    }
    else if(m.Name=="Push"){
        Prefix(m,I(OpCodes.Ldarg_0),I(OpCodes.Ldarg_0),F(OpCodes.Ldfld,headRef),I(OpCodes.Ldc_I4_1),I(OpCodes.Add),M(OpCodes.Call,ensureRef));changed.Add(m.FullName);
    }
    else if(m.Name is "Peek" or "Set"){
        Prefix(m,I(OpCodes.Ldarg_0),I(OpCodes.Ldarg_0),F(OpCodes.Ldfld,headRef),I(OpCodes.Ldarg_1),I(OpCodes.Sub),M(OpCodes.Call,ensureRef));changed.Add(m.FullName);
    }
    else if(m.Name=="Expand"){
        var il=m.Body.GetILProcessor();var ret=m.Body.Instructions.Single(i=>i.OpCode==OpCodes.Ret);
        foreach(var i in new[]{I(OpCodes.Ldarg_0),I(OpCodes.Ldarg_0),F(OpCodes.Ldfld,headRef),M(OpCodes.Call,ensureRef)})il.InsertBefore(ret,i);changed.Add(m.FullName);
    }
}
if(changed.Count!=9)throw new InvalidOperationException("Unexpected patch surface: "+string.Join(";",changed));
var added = new List<string> { ensure.FullName, grow.FullName };
LuaVarargsCompatibility.Apply(module, changed, added);
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
module.Write(output,new WriterParameters{DeterministicMvid=true,Timestamp=0});
Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new{input,output,sha256=Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(output))).ToLowerInvariant(),changed,added}));
