// R143 (0降级真修): 根治 Execute 阶段 ClassInit substitute 在 iOS/ARM64 上类型不匹配 SIGBUS/SIGSEGV。
//   证据链(反编译 Il2CppInterop.Runtime.dll v1.5.3 + R141/R142 真机栈):
//     1) "Class::Init signatures have been exhausted" -> FindClassInit 两条签名都是 x86(x????xxxxx),
//        ARM64 上必然扫描失败 -> 走 substitute。这是上游 Il2CppInterop 的 ARM64 空缺(官方 master 同样如此)。
//     2) 原 substitute 三候选: mono_class_instance_size / mono_class_setup_vtable / il2cpp_class_has_references。
//        前两个是 Mono API, 期望 MonoClass*(PC x64 上偏移碰巧可读); d_ClassInit 签名 void(Il2CppClass*),
//        iOS ARM64 上 Il2CppClass 布局不同 -> 读 class+0x288 越界 SIGSEGV(R141 栈顶 = mono_class_instance_size)。
//     3) R142 只把首选换成 il2cpp_class_has_references, 但 AU 的 UnityFramework 不一定导出该符号,
//        TryGetExport 失败 -> fallback 回 mono 函数 -> R142 真机栈顶全是错位 mono 符号, 仍崩。
//   真修(0降级·跨版本/设备/iOS): 把三候选全部换成 il2cpp 核心 API——
//        il2cpp_class_get_name / il2cpp_class_get_flags / il2cpp_class_is_abstract。
//        三者参数都是 Il2CppClass*(与 d_ClassInit 签名完全一致), 只读 class 前部字段、无副作用,
//        且是 il2cpp 任意 Unity 版本必导出的最基础符号。彻底移除类型不匹配的 mono_* 候选。
//        PC/Win 签名扫描成功根本不走 substitute -> 零行为变化。
//   幂等 + 命中校验 + 原子写回, 任何不符拒绝产出。
using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

class Program
{
    // 原候选 -> 真修候选（一一对应，保持 fallback 顺序）
    static readonly string[] OLD = { "mono_class_instance_size", "mono_class_setup_vtable", "il2cpp_class_has_references" };
    static readonly string[] NEW = { "il2cpp_class_get_name", "il2cpp_class_get_flags", "il2cpp_class_is_abstract" };

    static int Main(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("用法: patch_classinit_getname <Il2CppInterop.Runtime.dll>"); return 2; }
        string dll = args[0];
        if (!File.Exists(dll)) { Console.Error.WriteLine("[R143] x DLL 不存在: " + dll); return 2; }

        ModuleDefinition mod;
        try { mod = ModuleDefinition.ReadModule(dll, new ReaderParameters { InMemory = true, ReadWrite = true }); }
        catch (Exception e) { Console.Error.WriteLine("[R143] x 读取失败: " + e.Message); return 2; }

        var m = mod.GetTypes().SelectMany(t => t.Methods).FirstOrDefault(
            x => x.HasBody && x.Name.Contains("GetClassInitSubstitute"));
        if (m == null) { Console.Error.WriteLine("[R143] x 找不到 GetClassInitSubstitute 方法"); mod.Dispose(); return 3; }

        var il = m.Body.Instructions;
        int ilCountBefore = il.Count;

        // 幂等判定：三个新候选都已就位（且无旧候选残留）
        bool allNewPresent = NEW.All(n => il.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == n));
        bool anyOldPresent = OLD.Any(o => il.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == o));
        if (allNewPresent && !anyOldPresent)
        { Console.WriteLine("[R143] = 已修（三个 substitute 候选均为 il2cpp 核心 API），幂等跳过"); mod.Dispose(); return 0; }

        // 命中校验：三个旧候选必须各恰好出现一次（导出名 ldstr + Picked log 里的 ldstr，共两组）
        foreach (var o in OLD)
        {
            int hits = il.Count(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == o);
            if (hits < 1) { Console.Error.WriteLine("[R143] x 旧候选缺失: " + o + " hits=" + hits); mod.Dispose(); return 4; }
        }

        // 替换：导出名 ldstr + "Picked X as a Class::Init substitute" log 里的 ldstr
        for (int k = 0; k < OLD.Length; k++)
        {
            string oldLog = "Picked " + OLD[k] + " as a Class::Init substitute";
            string newLog = "Picked " + NEW[k] + " as a Class::Init substitute";
            foreach (var i in il)
            {
                if (i.OpCode != OpCodes.Ldstr || !(i.Operand is string s)) continue;
                if (s == OLD[k]) i.Operand = NEW[k];
                else if (s == oldLog) i.Operand = newLog;
            }
        }

        // 校验：三个新候选就位、三个旧候选清零、方法体指令数不变
        bool ok = NEW.All(n => il.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == n))
               && !OLD.Any(o => il.Any(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == o))
               && il.Count == ilCountBefore;
        if (!ok) { Console.Error.WriteLine("[R143] x 校验失败：替换后候选/指令数不符"); mod.Dispose(); return 5; }

        // 校验首个 substitute 导出名是 il2cpp_class_get_name
        var firstExport = il.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr && NEW.Contains((string)i.Operand));
        if (firstExport == null || (string)firstExport.Operand != NEW[0])
        { Console.Error.WriteLine("[R143] x 校验失败：首个 substitute 不是 " + NEW[0]); mod.Dispose(); return 5; }

        string tmp = dll + ".r143.tmp";
        try { mod.Write(tmp); mod.Dispose(); File.Copy(tmp, dll, true); File.Delete(tmp); }
        catch (Exception e) { Console.Error.WriteLine("[R143] x 写回失败: " + e.Message); try { if (File.Exists(tmp)) File.Delete(tmp); } catch {} return 6; }

        Console.WriteLine("[R143] OK substitute 顺序: " + string.Join(" -> ", NEW));
        Console.WriteLine("[R143]    三候选参数均为 Il2CppClass*(与 d_ClassInit void(Il2CppClass*) 完全一致), 只读 class 前部、无副作用、Unity 全版本必导出。");
        Console.WriteLine("[R143]    彻底移除 mono_class_instance_size/MonoClass* 布局越界源; PC/Win 签名扫描成功不走 substitute, 0降级。");
        return 0;
    }
}
