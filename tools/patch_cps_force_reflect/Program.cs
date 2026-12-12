using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// [R204] Il2CppClassPointerStore`1.cctor 强制所有类型走反射设值分支（真机 BUILD=f81d952 黑屏崩根治）。
//
// 真机崩栈（R203 装上后仍崩，一字不差）：
//   FastMethods:.cctor -> ldsfld CPS<UnityEngine.Object>::NativeClassPtr (==0)
//     -> GetIl2CppField(0,"m_CachedPtr") -> il2cpp_field_get_offset(野) -> SIGSEGV fault页0x0
//
// R203 为何失败（IL 实证 · CPS`1.cctor 144 条指令）：
//   指令 4 callvirt Type::get_IsEnum
//   指令 5 brtrue.s IL_001f   <- 只有 enum 走 IL_001f 的反射分支
//   指令 6-9 (非 enum): ldloc.0; get_TypeHandle; pop(R203); br IL_010a  <- 直接跳过设值
//   指令 10-83 反射分支: 读 Module.Name/Namespace/Name + OriginalNameAttribute
//   指令 84-88: GetIl2CppClass(module,ns,name) -> stsfld NativeClassPtr  <- 唯一的按名字设值
//   非 enum 类型（UnityEngine.Object）走 6-9，从不执行 84-88。
//   原始设计靠指令8的 RunClassConstructor(T.cctor) 触发 T 自己的 cctor 去设 NativeClassPtr，
//   但 R119/R130 全 DEFER 把 T.cctor 变成 no-op -> 永远设不上 -> 恒 0。
//   R203 把 RunClassConstructor->pop 只是不抛异常，仍然不设值 -> 还是 0。
//
// 修法（真修·跨 AU 版本/设备/iOS·成功路径零影响·不碰用户模组）：
//   指令 5 `brtrue.s IL_001f` -> `br.s IL_001f`（无条件跳转）。
//   让所有类型（含非 enum 的 UnityEngine.Object）都走 10-88 反射分支，
//   按 OriginalNameAttribute/module+ns+name 调 GetIl2CppClass 设上 NativeClassPtr。
//   这条路是 R132 已验证可用的路径（enum LoadSceneMode 的 CPS 指针就靠它设置）。
//   brtrue.s 与 br.s 同为 2 字节短跳转，target 不变，IL 不重排，栈平衡不变。
//   指令 6-9 变成死代码（不再执行），保留不影响。
//
// 幂等：已是 br.s 则跳过。结构不符（找不到 get_IsEnum+brtrue.s 且 target=紧跟指令）则拒绝盲改。
class PatchCpsForceReflect
{
    const string TYPE = "Il2CppInterop.Runtime.Il2CppClassPointerStore`1";

    static AssemblyDefinition Load(string path) => AssemblyDefinition.ReadAssembly(path,
        new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true,
                               AssemblyResolver = new DefaultAssemblyResolver() });

    static bool IsGetIsEnum(Instruction ins)
        => ins.OpCode == OpCodes.Callvirt
           && ins.Operand is MethodReference mr
           && mr.Name == "get_IsEnum";

    static int Main(string[] argv)
    {
        if (argv.Length < 1) { Console.Error.WriteLine("usage: patch_cps_force_reflect <Il2CppInterop.Runtime.dll>"); return 2; }
        string path = argv[0];
        try
        {
            var asm = Load(path);
            var t = asm.MainModule.GetTypes().FirstOrDefault(x => x.FullName == TYPE);
            if (t == null) throw new Exception("找不到 " + TYPE);
            var m = t.Methods.FirstOrDefault(x => x.IsConstructor && x.IsStatic && x.HasBody);
            if (m == null) throw new Exception("找不到 " + TYPE + ".cctor 方法体");

            var ins = m.Body.Instructions;
            // 找 get_IsEnum 后紧跟的 brtrue.s
            Instruction target = null;
            for (int i = 0; i < ins.Count - 1; i++)
            {
                if (IsGetIsEnum(ins[i]))
                {
                    var next = ins[i + 1];
                    if (next.OpCode == OpCodes.Brtrue_S)
                    {
                        target = next;
                        // target 必须指向 get_IsEnum 之后第 2 条（即紧邻 brtrue 之后的 ldloc.0 反射入口）
                        if (!ReferenceEquals(target.Next, ins[i + 2]))
                            throw new Exception("brtrue.s target 不是紧邻下一条，IL 结构变了，拒绝盲改");
                    }
                    else if (next.OpCode == OpCodes.Br_S)
                    {
                        Console.WriteLine("[r204] 已是 br.s（无条件反射），已注入或结构变化，跳过（幂等）");
                        asm.Dispose();
                        return 0;
                    }
                    break;
                }
            }
            if (target == null) throw new Exception("找不到 get_IsEnum + brtrue.s 模式，IL 结构变了，拒绝盲改");

            target.OpCode = OpCodes.Br_S;   // 2 字节短跳转 -> 2 字节短跳转，target(Operand) 不变
            Console.WriteLine("[r204] 已把 " + TYPE + ".cctor 的 brtrue.s -> br.s（所有类型强制走反射设 NativeClassPtr）");

            string tmp = path + ".r204tmp";
            asm.Write(tmp);
            asm.Dispose();
            File.Copy(tmp, path, true);
            File.Delete(tmp);
            Console.WriteLine("[r204] 完成：UnityEngine.Object 等非 enum 类型也走 GetIl2CppClass 按名字取 class，不再恒 0");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("[r204] !! 补丁失败: " + e); return 1; }
    }
}
