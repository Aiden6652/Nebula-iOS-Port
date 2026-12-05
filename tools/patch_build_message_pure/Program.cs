using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// [R170] 包络式根治 Il2CppException.BuildMessage 路径上的全部 native 崩点。
//
// 背景 / 纠正：
//   R169 只断了 BuildMessage 尾部的 `new Il2CppSystem.Exception(exc).ToString(false,true)`
//   坏链（GetString 后直接 ret）。真机 BUILD=0baa9de 证实 R169 生效（PatchAll 跑满
//   seq=160 ok=158），但仍崩在 cctor-init Il2CppException 之后，pc=0x3012773e2c（mono JIT 段）。
//   Cecil 元数据权威：Il2CppException : System.Exception（纯托管基类），构造函数
//   base(BuildMessage(exc)) -> System.Exception::.ctor(string) 完全无 native 依赖。
//   故"base 构造坏链"不成立；R169 补丁版 BuildMessage 里唯一残留 native 调用是
//   il2cpp_format_exception（IL_004E，裸 P/Invoke，不受 R123/R125 的
//   il2cpp_runtime_invoke wrapper 保护）。R115 判据"崩前最后 cctor-init = 元凶类"指向此类。
//
// 修法（包络式·0降级·跨版本/设备/iOS·不动 NOS/IPA/PC 零变化）：
//   把 BuildMessage 改成完全纯托管：
//     - 保留官方 ParseMessageHook 逃生口（if (hook != null) return hook(exc);）不变量；
//     - 其余分支不再调用 il2cpp_format_exception / GetString，直接返回固定短串。
//   这样 Il2CppException 构造.path 上零 native 调用，无论具体崩在 format_exception 内部
//   还是其下游，全部消除。异常消息文本退化为固定串（R169 已丢弃 stack trace，玩家零感知；
//   NOS/BepInEx 不依赖该文本做逻辑判断）。
//
// 幂等：方法体已无 il2cpp_format_exception call 且指令数很少 -> 跳过。
// 原子写回：先 .tmp 再 File.Copy（R78 截断教训）。
class PatchBuildMessagePure
{
    const string FALLBACK_MSG = "IL2CPP exception";

    static int Main(string[] argv)
    {
        if (argv.Length < 1)
        {
            Console.Error.WriteLine("usage: patch_build_message_pure <Il2CppInterop.Runtime.dll>");
            return 2;
        }
        string path = argv[0];
        try
        {
            var asm = AssemblyDefinition.ReadAssembly(path,
                new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true,
                                       AssemblyResolver = new DefaultAssemblyResolver() });
            var mod = asm.MainModule;

            var targets = mod.GetTypes()
                .Where(t => t.FullName == "Il2CppInterop.Runtime.Il2CppException")
                .SelectMany(t => t.Methods)
                .Where(m => m.Name == "BuildMessage" && m.IsStatic && m.IsPrivate && m.HasBody
                         && m.Parameters.Count == 1
                         && m.Parameters[0].ParameterType.MetadataType == MetadataType.IntPtr
                         && m.ReturnType.MetadataType == MetadataType.String)
                .ToList();
            if (targets.Count == 0)
                throw new Exception("找不到 Il2CppException::BuildMessage(native int)->string");
            Console.WriteLine("[r170] 找到 " + targets.Count + " 个 BuildMessage");

            int patched = 0, skipped = 0;
            foreach (var m in targets)
            {
                var ins = m.Body.Instructions;

                // 找 il2cpp_format_exception call（native 崩点源）
                Instruction fmtCall = ins.FirstOrDefault(i =>
                    i.OpCode == OpCodes.Call && i.Operand is MethodReference mr
                    && mr.Name == "il2cpp_format_exception");

                // 幂等：无 format_exception call -> 已纯托管
                if (fmtCall == null)
                {
                    skipped++;
                    Console.WriteLine("[r170] 已纯托管(无 il2cpp_format_exception)，跳过: " + m.FullName);
                    continue;
                }

                // 找 ParseMessageHook 分支的终点：第一个 callvirt ...Invoke 之后的 ret
                Instruction invokeCall = ins.FirstOrDefault(i =>
                    i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr2
                    && mr2.Name == "Invoke");
                if (invokeCall == null)
                    throw new Exception("找不到 ParseMessageHook 的 Invoke callvirt，拒绝产出");
                Instruction hookRet = null;
                for (var cur = invokeCall.Next; cur != null; cur = cur.Next)
                    if (cur.OpCode == OpCodes.Ret) { hookRet = cur; break; }
                if (hookRet == null)
                    throw new Exception("找不到 ParseMessageHook 分支的 ret，拒绝产出");

                // 找 brfalse.s（hook!=null 判定），其后段将被整体替换为 fallback
                Instruction brfalse = ins.FirstOrDefault(i =>
                    (i.OpCode == OpCodes.Brfalse || i.OpCode == OpCodes.Brfalse_S)
                    && i.Previous != null && i.Previous.OpCode == OpCodes.Ldsfld);

                var il = m.Body.GetILProcessor();

                // 删除 hookRet 之后的所有指令（native 分支整段）
                var toRemove = ins.SkipWhile(i => i != hookRet).Skip(1).ToList();
                foreach (var r in toRemove) il.Remove(r);

                // 追加纯托管 fallback：ldstr FALLBACK_MSG; ret
                var ldstr = il.Create(OpCodes.Ldstr, FALLBACK_MSG);
                var ret = il.Create(OpCodes.Ret);
                il.InsertAfter(hookRet, ldstr);
                il.InsertAfter(ldstr, ret);

                // 修正 brfalse 跳转目标 -> 新 fallback 起点
                if (brfalse != null) brfalse.Operand = ldstr;

                // 清异常子句（若 R169 之前残留；当前实测为0，防御性）
                if (m.Body.ExceptionHandlers.Count > 0) m.Body.ExceptionHandlers.Clear();

                patched++;
                Console.WriteLine("[r170] " + m.FullName
                    + " -> 纯托管(ParseMessageHook 保留 + 固定串 fallback，零 native)");
                Console.WriteLine("[r170]   删除 native 分支指令 " + toRemove.Count + " 条");
            }

            string tmp = path + ".r170tmp";
            asm.Write(tmp);
            asm.Dispose();
            File.Copy(tmp, path, true);
            File.Delete(tmp);
            Console.WriteLine("[r170] 完成，改写 " + patched + " / 跳过 " + skipped);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("[r170] ✗ 失败: " + e);
            return 1;
        }
    }
}
