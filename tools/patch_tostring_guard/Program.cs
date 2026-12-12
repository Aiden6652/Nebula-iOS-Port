using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// [R202] Il2CppSystem.Object.ToString 虚方法表守卫（真机 BUILD=51d5a7d 崩点根治）。
//
// 真机崩栈（R200 匿名页修好 brk 后第一次走通 PatchAll 暴露的下一层 bug）：
//   Nebula.Patches.BlockAULoggerWarningPatch:Prefix (message.ToString())
//     -> Il2CppSystem.Object:ToString
//       -> Il2CppInterop.Runtime.IL2CPP:il2cpp_object_get_virtual_method <0x7>
//         -> SIGSEGV, [R158] fault页=0x0, native ldr 野指针。
//
// 根因：Il2Cppmscorlib.dll 里 Object.ToString 的 IL：
//   ldarg.0; call Il2CppObjectBaseToPtrNotNull; pop          // null 检查
//   ldc.i4.0; conv.u; stloc.1                                // 异常句柄=0
//   ldarg.0; call Il2CppObjectBaseToPtr                      // -> obj
//   ldsfld NativeMethodInfoPtr_ToString                      // -> methodInfo
//   call il2cpp_object_get_virtual_method(obj, methodInfo)   // ← methodInfo=0 时 native 解引用崩
//   ...
//   NativeMethodInfoPtr_ToString 由 Object..cctor 填充；按 R193 全 DEFER 策略
//   Object.cctor 永不执行（放行它会 R195 活锁），故该静态字段恒为 0。
//   il2cpp_object_get_virtual_method(obj, 0) native 侧读 methodInfo->klass -> 0 页 -> SIGSEGV。
//
// 修法（参数有效性守卫·跨 AU 版本/设备/iOS 通用·成功路径零影响）：
//   在 ldsfld methodInfo 之后插守卫：methodInfo 不可读(==0 或页不可读)时，
//   弹栈返回安全字符串 "<il2cpp-object>"，不再调 native。methodInfo 有效时
//   恒透传，行为与 PC 现场生成 interop 完全一致（与 R125 守卫同款宿主导出函数）。
//   这只在原本必崩的异常路径上安全降级，不跳过任何正常 ToString 功能。
//
// 幂等：已注入 nebula_method_readable 调用则跳过。原子写回。
class PatchToStringGuard
{
    const string TYPE = "Il2CppSystem.Object";
    const string METHOD = "ToString";
    const string GUARD = "nebula_method_readable";
    const string MODULE = "nebula_guard";
    const string VIRT = "il2cpp_object_get_virtual_method";
    const string SAFE = "<il2cpp-object>";

    static AssemblyDefinition Load(string path) => AssemblyDefinition.ReadAssembly(path,
        new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true,
                               AssemblyResolver = new DefaultAssemblyResolver() });

    static MethodDefinition EnsureGuard(ModuleDefinition mod, TypeDefinition type)
    {
        var g = type.Methods.FirstOrDefault(x => x.Name == GUARD);
        if (g != null) return g;

        g = new MethodDefinition(GUARD,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.PInvokeImpl
                | MethodAttributes.HideBySig,
            mod.TypeSystem.Boolean);
        g.Parameters.Add(new ParameterDefinition("method", ParameterAttributes.None, mod.TypeSystem.IntPtr));

        var moduleRef = mod.ModuleReferences.FirstOrDefault(m => m.Name == MODULE)
                        ?? new ModuleReference(MODULE);
        if (!mod.ModuleReferences.Contains(moduleRef)) mod.ModuleReferences.Add(moduleRef);
        g.PInvokeInfo = new PInvokeInfo(PInvokeAttributes.CallConvCdecl
                                        | PInvokeAttributes.CharSetAnsi, GUARD, moduleRef);
        type.Methods.Add(g);
        Console.WriteLine("[r202] 注入 P/Invoke " + GUARD + " -> " + MODULE + ":" + GUARD);
        return g;
    }

    static bool AlreadyPatched(MethodDefinition m)
        => m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == GUARD);

    static void Rewrite(MethodDefinition m, MethodDefinition guard)
    {
        var il = m.Body.GetILProcessor();
        // 找 il2cpp_object_get_virtual_method 的 call 指令
        var callVirt = m.Body.Instructions.FirstOrDefault(
            i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == VIRT);
        if (callVirt == null) throw new Exception("找不到 " + VIRT + " 调用点");

        // callVirt 前一条应是 ldsfld（加载 methodInfo）。守卫插在其后、callVirt 之前。
        var ldsfld = callVirt.Previous;
        if (ldsfld == null || ldsfld.OpCode != OpCodes.Ldsfld)
            throw new Exception(VIRT + " 前一条不是 ldsfld，IL 结构变了，拒绝盲改");

        var ok = il.Create(OpCodes.Nop); // 占位：methodInfo 有效 -> 跳回原路径

        // [stack: obj, methodInfo]
        var guardSeq = new[]
        {
            il.Create(OpCodes.Dup),                    // [obj, mi, mi]
            il.Create(OpCodes.Call, guard),            // [obj, mi, bool]
            il.Create(OpCodes.Brtrue_S, ok),           // [obj, mi] 有效 -> 继续
            il.Create(OpCodes.Pop),                    // [obj]
            il.Create(OpCodes.Pop),                    // []
            il.Create(OpCodes.Ldstr, SAFE),            // [safe string]
            il.Create(OpCodes.Ret),                    // return safe
            ok,                                        // 目标：原 ldsfld 之后、callVirt 之前
        };
        foreach (var ins in guardSeq) il.InsertBefore(callVirt, ins);

        // 修正短分支 -> 长分支（插入的指令可能超出 short 范围，统一用 long 形式重设）
        var br = guardSeq[2];
        br.OpCode = OpCodes.Brtrue;
        Console.WriteLine("[r202] 已在 " + VIRT + " 前插入 methodInfo 可读性守卫，无效 -> \"" + SAFE + "\"");
    }

    static int Main(string[] argv)
    {
        if (argv.Length < 1) { Console.Error.WriteLine("usage: patch_tostring_guard <Il2Cppmscorlib.dll>"); return 2; }
        string path = argv[0];
        try
        {
            var asm = Load(path);
            var t = asm.MainModule.GetTypes().FirstOrDefault(x => x.FullName == TYPE);
            if (t == null) throw new Exception("找不到 " + TYPE);
            var m = t.Methods.FirstOrDefault(x => x.Name == METHOD && x.HasBody);
            if (m == null) throw new Exception("找不到 " + TYPE + "." + METHOD + " 方法体");

            if (AlreadyPatched(m)) { Console.WriteLine("[r202] 已注入，跳过（幂等）"); asm.Dispose(); return 0; }

            var guard = EnsureGuard(asm.MainModule, t);
            Rewrite(m, guard);

            string tmp = path + ".r202tmp";
            asm.Write(tmp);
            asm.Dispose();
            File.Copy(tmp, path, true);
            File.Delete(tmp);
            Console.WriteLine("[r202] 完成：Object.ToString methodInfo 无效时安全返回，不再空指针崩");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("[r202] !! 补丁失败: " + e); return 1; }
    }
}
