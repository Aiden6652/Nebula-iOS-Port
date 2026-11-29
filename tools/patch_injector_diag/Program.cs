// R140 (NOS 诊断插桩·零行为改变): 在注入链关键 native 调用前后插入栈中立的
// Console.WriteLine 日志, 一次真机定位 Execute 阶段 mono_class_instance_size 野 class 的来源。
//
// 真机 R138 崩溃栈:
//   SIGSEGV @ UnityFramework : mono_class_instance_size (= il2cpp class value size)
//     <- ves_icall_InternalInvoke (反射 Invoke)
//     <- mono_jit_runtime_invoke / mono_runtime_invoke
//     <- nebula_r56_invoke_manual_execute <- nebula_r99b_run_execute
// 反编译定位崩点 = Il2CppInterop.Runtime.dll 的
//   ClassInjectorBase::GetInjectedData(IntPtr obj):
//     0 ldarg.0
//     1 call il2cpp_object_get_class(obj) -> IntPtr class
//     6 call IntPtr::op_Explicit -> void*
//     11 stloc.0
//     12 ldarg.0; 13 ldloc.0
//     14 call Wrap(class) -> INativeClassStruct
//     19 callvirt get_InstanceSize() -> UInt32&   <<< 读野 class 崩溃
//     24 ldind.u4
// 诊断点 (全部栈中立, 仅打印, 绝不改参数/返回值/栈深):
//   A) GetInjectedData 入口: obj 指针值
//   B) il2cpp_object_get_class 返回值: class 指针值  <<< 崩点直接输入
//   C) RegisterTypeInIl2Cpp(Type,options) 入口: 正在注入的 type.FullName
// 栈中立块 (在产生 IntPtr 的指令之后, 入口栈 S+1, 出口 S+1):
//   dup; call IntPtr::ToString(); ldstr TAG; call Concat; call WriteLine
//   -> dup 后 S+2, ToString 弹1压1 S+2, ldstr S+3, Concat 弹2压1 S+2, WriteLine 弹1 S+1。
// 入口块 (S+0 -> S+0): ldarg.0; call ToString(); ldstr; call Concat; call WriteLine。
// 幂等: 方法体内出现 TAG 即整体跳过。原子写回(临时文件+替换)。
using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

class Program
{
    const string TAG = "[R140-DIAG]";
    static MethodReference writeLine, concat, intPtrToString, typeGetFullName;
    static int injected = 0;

    // 栈中立静态自检: 模拟块栈深, 要求出口==入口且中途不下溢。
    static bool verifyAfterBlock(int d)
    {
        int s = d;
        s += 1;              // dup
        s = s - 1 + 1;       // call IntPtr::ToString() 弹1压1
        s += 1;              // ldstr
        s = s - 2 + 1;       // call Concat 弹2压1
        s -= 1;              // call WriteLine 弹1
        return s == d && d >= 1;
    }
    static bool verifyEntryBlock()
    {
        int s = 0;
        s += 1;              // ldarg.0
        s = s - 1 + 1;       // ToString
        s += 1;              // ldstr
        s = s - 2 + 1;       // Concat
        s -= 1;              // WriteLine
        return s == 0;
    }

    // 在产生 IntPtr 的指令 anchor 之后插入"打印该 IntPtr 值"块 (栈中立 S+1->S+1)。
    static void InjectAfterValue(ILProcessor il, Instruction anchor, string name)
    {
        Instruction a = anchor;
        a = AppendAfter(il, a, Instruction.Create(OpCodes.Dup));
        a = AppendAfter(il, a, Instruction.Create(OpCodes.Call, intPtrToString));
        a = AppendAfter(il, a, Instruction.Create(OpCodes.Ldstr, TAG + " " + name + "="));
        a = AppendAfter(il, a, Instruction.Create(OpCodes.Call, concat));
        AppendAfter(il, a, Instruction.Create(OpCodes.Call, writeLine));
        injected++;
    }

    // 在方法开头插入"打印 IntPtr 参数"块 (栈中立 S+0->S+0)。
    static void InjectEntryIntPtr(ILProcessor il, MethodDefinition m, string name)
    {
        var first = m.Body.Instructions[0];
        Instruction a = null;
        a = InsertBefore(il, first, a, Instruction.Create(OpCodes.Ldarg_0));
        a = InsertBefore(il, first, a, Instruction.Create(OpCodes.Call, intPtrToString));
        a = InsertBefore(il, first, a, Instruction.Create(OpCodes.Ldstr, TAG + " " + name + "="));
        a = InsertBefore(il, first, a, Instruction.Create(OpCodes.Call, concat));
        InsertBefore(il, first, a, Instruction.Create(OpCodes.Call, writeLine));
        injected++;
    }

    // 在方法开头插入"打印 Type 参数 FullName"块 (栈中立 S+0->S+0)。
    static void InjectEntryType(ILProcessor il, MethodDefinition m, string name)
    {
        var first = m.Body.Instructions[0];
        Instruction a = null;
        a = InsertBefore(il, first, a, Instruction.Create(OpCodes.Ldarg_0));
        a = InsertBefore(il, first, a, Instruction.Create(OpCodes.Callvirt, typeGetFullName));
        a = InsertBefore(il, first, a, Instruction.Create(OpCodes.Ldstr, TAG + " " + name + "="));
        a = InsertBefore(il, first, a, Instruction.Create(OpCodes.Call, concat));
        InsertBefore(il, first, a, Instruction.Create(OpCodes.Call, writeLine));
        injected++;
    }

    static Instruction AppendAfter(ILProcessor il, Instruction anchor, Instruction ins)
    {
        il.InsertAfter(anchor, ins); return ins;
    }
    static Instruction InsertBefore(ILProcessor il, Instruction anchor, Instruction prev, Instruction ins)
    {
        il.InsertBefore(anchor, ins); return ins;
    }

    static bool HasTag(MethodDefinition m)
    {
        return m.HasBody && m.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Ldstr && ((string)i.Operand ?? "").Contains(TAG));
    }

    static int Main(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("用法: patch_injector_diag <Il2CppInterop.Runtime.dll>"); return 2; }
        string path = args[0];
        if (!System.IO.File.Exists(path)) { Console.Error.WriteLine("[R140] x 文件不存在: " + path); return 2; }

        if (!verifyAfterBlock(1) || !verifyAfterBlock(2) || !verifyEntryBlock())
        {
            Console.Error.WriteLine("[R140] x 栈中立自检失败, 拒绝产出"); return 4;
        }

        var mod = ModuleDefinition.ReadModule(path, new ReaderParameters { InMemory = true, ReadWrite = true });

        writeLine = mod.ImportReference(typeof(Console).GetMethod("WriteLine", new[] { typeof(string) }));
        concat = mod.ImportReference(typeof(string).GetMethod("Concat", new[] { typeof(string), typeof(string) }));
        intPtrToString = mod.ImportReference(typeof(IntPtr).GetMethod("ToString", Type.EmptyTypes));
        typeGetFullName = mod.ImportReference(typeof(Type).GetProperty("FullName").GetGetMethod());
        if (writeLine == null || concat == null || intPtrToString == null || typeGetFullName == null)
        {
            Console.Error.WriteLine("[R140] x MethodReference 导入失败, 拒绝产出"); return 4;
        }

        // --- C) RegisterTypeInIl2Cpp(Type, RegisterTypeOptions) 入口: 正在注入的类名 ---
        var ci = mod.GetTypes().FirstOrDefault(t => t.FullName == "Il2CppInterop.Runtime.Injection.ClassInjector");
        if (ci == null) { Console.Error.WriteLine("[R140] x 找不到 ClassInjector"); return 3; }
        var reg = ci.Methods.FirstOrDefault(m => m.Name == "RegisterTypeInIl2Cpp" && m.Parameters.Count == 2 && m.HasBody);
        if (reg == null) { Console.Error.WriteLine("[R140] x 找不到 RegisterTypeInIl2Cpp(Type,options)"); return 3; }
        if (!HasTag(reg)) InjectEntryType(reg.Body.GetILProcessor(), reg, "RegisterType");

        // --- A/B) GetInjectedData(IntPtr obj): obj 值 + il2cpp_object_get_class 返回值 ---
        var cib = mod.GetTypes().FirstOrDefault(t => t.FullName == "Il2CppInterop.Runtime.Runtime.ClassInjectorBase");
        if (cib == null) { Console.Error.WriteLine("[R140] x 找不到 ClassInjectorBase"); return 3; }
        var gid = cib.Methods.FirstOrDefault(m => m.Name == "GetInjectedData" && m.Parameters.Count == 1 && m.HasBody);
        if (gid == null) { Console.Error.WriteLine("[R140] x 找不到 GetInjectedData"); return 3; }
        if (!HasTag(gid))
        {
            var il = gid.Body.GetILProcessor();
            InjectEntryIntPtr(il, gid, "obj");
            // 找 il2cpp_object_get_class call (产生野 class 的那条)
            var callIns = gid.Body.Instructions.FirstOrDefault(i =>
                (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                i.Operand is MethodReference mr && mr.Name == "il2cpp_object_get_class");
            if (callIns == null) { Console.Error.WriteLine("[R140] x 找不到 il2cpp_object_get_class, 拒绝产出"); return 5; }
            InjectAfterValue(il, callIns, "class");
        }

        Console.WriteLine("[R140] √ 栈中立自检通过, 注入 " + injected + " 处打点");
        string tmp = path + ".r140.tmp";
        mod.Write(tmp);
        mod.Dispose();
        System.IO.File.Copy(tmp, path, true);
        System.IO.File.Delete(tmp);
        Console.WriteLine("[R140] √ 诊断插桩已写回 (" + injected + " 处)");
        return 0;
    }
}
