using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// [R203] Il2CppClassPointerStore`1.cctor 内 RunClassConstructor 去活锁（真机 BUILD=83d8afc 黑屏崩根治）。
//
// 真机崩栈：
//   FastMethods:.cctor (85次重试)
//     -> ldsfld Il2CppClassPointerStore`1<UnityEngine.Object>::NativeClassPtr (==0)
//     -> GetIl2CppField(0,"m_CachedPtr") -> il2cpp_field_get_offset(野) -> SIGSEGV fault页0x0
//   同时 NebulaLoader fatal: RegisterTypeInIl2Cpp(Il2CppToMonoDelegateReference)
//     -> 基类链要求 Il2CppClassPointerStore<System.Object>.NativeClassPtr != 0 -> 也是 0 -> "does not inherit"。
//
// 根因（IL 实证 · Il2CppInterop.Runtime.dll 的 CPS`1.cctor 144 条指令）：
//   指令 8/109/133 三处 RuntimeHelpers.RunClassConstructor(typeHandle)。
//   R119 全 DEFER 策略下，这些 RunClassConstructor 触发的实参类 cctor 全部失败重试，
//   导致 CPS`1.cctor 自身抛异常、mono 不标记 initialized，被反复调用 567 次，
//   走到 82/88 设 NativeClassPtr 之前就中断 -> NativeClassPtr 恒为 0。
//   R201 放行 CPS`1.cctor 本身没用——祸根在它内部这 3 处 RunClassConstructor。
//
// 修法（跨 AU 版本/设备/iOS · 成功路径零影响 · 不碰用户模组）：
//   把这 3 处 `call RuntimeHelpers.RunClassConstructor` 替换成 `pop`：
//     原 IL: ldloc/ldftn ... get_TypeHandle; call RunClassConstructor(TypeHandle)  // 吃掉 handle 压栈
//     改 IL: ... get_TypeHandle; pop                                             // 同样吃掉 handle，栈平衡
//   R119 策略本就禁止这些 cctor 执行（DEFER 成 no-op），这里让 CPS.cctor 不再因它们抛异常，
//   顺利走到 82/88 用纯 native GetIl2CppClass/GetIl2CppNestedType 设上 NativeClassPtr。
//   对 PC 现场生成 interop 无影响（此 dll 仅 iOS 构建链用）。
//
// 幂等：3 处都已替换则跳过。原子写回。找不到目标/结构变了则拒绝盲改。
class PatchCpsCctor
{
    const string TYPE = "Il2CppInterop.Runtime.Il2CppClassPointerStore`1";
    const string RCC = "RunClassConstructor";

    static AssemblyDefinition Load(string path) => AssemblyDefinition.ReadAssembly(path,
        new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true,
                               AssemblyResolver = new DefaultAssemblyResolver() });

    static bool IsRunClassConstructor(Instruction ins)
        => ins.OpCode == OpCodes.Call
           && ins.Operand is MethodReference mr
           && mr.Name == RCC
           && mr.DeclaringType != null
           && mr.DeclaringType.Name == "RuntimeHelpers";

    static int Main(string[] argv)
    {
        if (argv.Length < 1) { Console.Error.WriteLine("usage: patch_cps_cctor <Il2CppInterop.Runtime.dll>"); return 2; }
        string path = argv[0];
        try
        {
            var asm = Load(path);
            var t = asm.MainModule.GetTypes().FirstOrDefault(x => x.FullName == TYPE);
            if (t == null) throw new Exception("找不到 " + TYPE);
            var m = t.Methods.FirstOrDefault(x => x.IsConstructor && x.IsStatic && x.HasBody);
            if (m == null) throw new Exception("找不到 " + TYPE + ".cctor 方法体");

            var targets = m.Body.Instructions.Where(IsRunClassConstructor).ToList();
            if (targets.Count == 0)
            {
                Console.WriteLine("[r203] 无 RunClassConstructor 残留，已注入或结构变化，跳过（幂等）");
                asm.Dispose();
                return 0;
            }
            if (targets.Count != 3)
                throw new Exception("RunClassConstructor 数量=" + targets.Count + "（预期 3），IL 结构变了，拒绝盲改");

            foreach (var ins in targets)
            {
                ins.OpCode = OpCodes.Pop;
                ins.Operand = null;
            }
            Console.WriteLine("[r203] 已把 " + TYPE + ".cctor 的 3 处 RunClassConstructor -> pop（栈平衡去活锁）");

            string tmp = path + ".r203tmp";
            asm.Write(tmp);
            asm.Dispose();
            File.Copy(tmp, path, true);
            File.Delete(tmp);
            Console.WriteLine("[r203] 完成：CPS.cctor 不再因 DEFER 类 cctor 抛异常，NativeClassPtr 可被 82/88 正常设置");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("[r203] !! 补丁失败: " + e); return 1; }
    }
}
