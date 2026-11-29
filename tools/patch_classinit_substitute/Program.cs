// R142 (0降级真修): 根治 Execute 阶段 ClassInit substitute 读 MonoClass* 布局越界 SIGSEGV。
//   证据链:
//     1) 真机日志 "Class::Init signatures have been exhausted, using a substitute!" -> FindClassInit 走 substitute。
//     2) 反编译 InjectorHelpers.<FindClassInit>g__GetClassInitSubstitute:
//        首选 TryGetIl2CppExport("mono_class_instance_size") -> Marshal.GetDelegateForFunctionPointer<d_ClassInit>。
//     3) 崩溃栈符号 = mono_class_instance_size, 读 class+0x288 (ldrsw) SIGSEGV。
//   根因: d_ClassInit 签名 void(Il2CppClass*)，但 mono_class_instance_size 是 Mono API，期望 MonoClass*。
//         PC x64 上 0x288 偏移碰巧可读; iOS ARM64 上 Il2CppClass 布局不同 -> 0x288 落不可读区 -> SIGSEGV。
//   真修(0降级·跨版本/设备/iOS): 把 substitute 首选换成 il2cpp_class_has_references
//        (标准 il2cpp 导出, 参数就是 Il2CppClass*, 读 class 前部 bool, 无副作用)。
//        仅交换 3 个候选的优先级, 完整 fallback 链保留 (含原 mono_class_instance_size 兜底)。
//        PC/Win 签名扫描成功根本不走 substitute -> 零行为变化。
//   幂等 + 命中校验 + 原子写回, 任何不符拒绝产出。
using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

class Program
{
    const string SAFE = "il2cpp_class_has_references";
    const string UNSAFE = "mono_class_instance_size";

    static int Main(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("用法: patch_classinit_substitute <Il2CppInterop.Runtime.dll>"); return 2; }
        string dll = args[0];
        if (!File.Exists(dll)) { Console.Error.WriteLine("[R142] x DLL 不存在: " + dll); return 2; }

        ModuleDefinition mod;
        try { mod = ModuleDefinition.ReadModule(dll, new ReaderParameters { InMemory = true, ReadWrite = true }); }
        catch (Exception e) { Console.Error.WriteLine("[R142] x 读取失败: " + e.Message); return 2; }

        var m = mod.GetTypes().SelectMany(t => t.Methods).FirstOrDefault(
            x => x.HasBody && x.Name.Contains("GetClassInitSubstitute"));
        if (m == null) { Console.Error.WriteLine("[R142] x 找不到 GetClassInitSubstitute 方法"); mod.Dispose(); return 3; }

        var il = m.Body.Instructions;
        var ldstrs = il.Where(i => i.OpCode == OpCodes.Ldstr && i.Operand is string).ToList();

        var iUnsafe = ldstrs.FirstOrDefault(i => (string)i.Operand == UNSAFE);
        var iSafe = ldstrs.FirstOrDefault(i => (string)i.Operand == SAFE);
        var iMid = ldstrs.FirstOrDefault(i => (string)i.Operand == "mono_class_setup_vtable");
        if (iUnsafe == null || iSafe == null || iMid == null)
        { Console.Error.WriteLine("[R142] x substitute 候选字符串缺失（unsafe/safe/mid）"); mod.Dispose(); return 4; }

        int posUnsafe = il.IndexOf(iUnsafe), posSafe = il.IndexOf(iSafe), posMid = il.IndexOf(iMid);
        // 幂等：safe 已在最前
        if (posSafe < posUnsafe && posSafe < posMid)
        { Console.WriteLine("[R142] = 已修（il2cpp_class_has_references 为首选），幂等跳过"); mod.Dispose(); return 0; }

        string logUnsafe = "Picked " + UNSAFE + " as a Class::Init substitute";
        string logSafe = "Picked " + SAFE + " as a Class::Init substitute";
        var iLogUnsafe = ldstrs.FirstOrDefault(i => (string)i.Operand == logUnsafe);
        var iLogSafe = ldstrs.FirstOrDefault(i => (string)i.Operand == logSafe);

        iUnsafe.Operand = SAFE;
        iSafe.Operand = UNSAFE;
        if (iLogUnsafe != null) iLogUnsafe.Operand = logSafe;
        if (iLogSafe != null) iLogSafe.Operand = logUnsafe;

        var firstExport = il.FirstOrDefault(i => i.OpCode == OpCodes.Ldstr &&
            ((string)i.Operand == SAFE || (string)i.Operand == UNSAFE || (string)i.Operand == "mono_class_setup_vtable"));
        if (firstExport == null || (string)firstExport.Operand != SAFE)
        { Console.Error.WriteLine("[R142] x 校验失败：首个 substitute 不是 " + SAFE); mod.Dispose(); return 5; }

        string tmp = dll + ".r142.tmp";
        try { mod.Write(tmp); mod.Dispose(); File.Copy(tmp, dll, true); File.Delete(tmp); }
        catch (Exception e) { Console.Error.WriteLine("[R142] x 写回失败: " + e.Message); try { if (File.Exists(tmp)) File.Delete(tmp); } catch {} return 6; }

        Console.WriteLine("[R142] OK substitute 顺序: " + SAFE + " -> mono_class_setup_vtable -> " + UNSAFE);
        Console.WriteLine("[R142]    iOS/ARM64: il2cpp_class_has_references(Il2CppClass*) 类型匹配、读 class 前部、无副作用, 根治 mono_class_instance_size(MonoClass*) 读 0x288 越界 SIGSEGV。");
        Console.WriteLine("[R142]    PC/Win: 签名扫描成功不走 substitute, 零行为变化; fallback 链完整保留, 0降级。");
        return 0;
    }
}
