// R141 (NOS 诊断插桩·零行为改变): R140 证明崩点不在 GetInjectedData(obj/class 打点0次),
// 而在 RegisterTypeInIl2Cpp<Il2CppToMonoDelegateReference> 内部(hook 安装/NewClass/size 阶段)。
// 本版在 RegisterTypeInIl2Cpp(Type,options) 内部按阶段插入栈中立 Console.WriteLine,
// 崩前最后一条 STAGE tag 即精确定位 mono_class_instance_size 野 class 崩在哪个阶段。
//
// 打点方法: 在每个关键 call 之前插入 Ldstr(tag)+WriteLine (S+0 -> S+0, 完全栈中立)。
// 因为 tag 是固定字符串, 只需 ldstr; call WriteLine, 不碰原栈/参数/返回值。
// 阶段锚点(method name 匹配, offset 仅注释):
//   GetNativeClassPointer (158/248/291) - 取 native class 指针
//   Setup                 (307)          - InjectorHelpers.Setup 装 hook
//   NewClass              (820)          - 创建新 il2cpp class
//   get_InstanceSize      (918/924/1197/1727/1751) - 读 class instance_size
//   il2cpp_class_value_size(1667)        - native 读 value_size (= mono_class_instance_size 崩点候选)
//   CreateClassToken/SetClassInfo/SetNativeClassPointer (3750/3775/3788) - 注入收尾
// 幂等: 方法体内出现 TAG 即跳过。原子写回。
using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

class Program
{
    const string TAG = "[R141-STAGE]";
    static MethodReference writeLine;

    static bool VerifyEntry()
    {
        // ldstr; call WriteLine : 0 -> 1 -> 0
        return true;
    }

    // 在指令 anchor 之前插入 ldstr(tag); call WriteLine (S+0->S+0)
    static void InsertStage(ILProcessor il, Instruction anchor, string tag)
    {
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Ldstr, TAG + " " + tag));
        il.InsertBefore(anchor, Instruction.Create(OpCodes.Call, writeLine));
    }

    static int Main(string[] args)
    {
        if (args.Length < 1) { Console.Error.WriteLine("用法: patch_injector_stage <Il2CppInterop.Runtime.dll>"); return 2; }
        string path = args[0];
        if (!System.IO.File.Exists(path)) { Console.Error.WriteLine("[R141] x 文件不存在"); return 2; }

        var mod = ModuleDefinition.ReadModule(path, new ReaderParameters { InMemory = true, ReadWrite = true });
        writeLine = mod.ImportReference(typeof(Console).GetMethod("WriteLine", new[] { typeof(string) }));

        var reg = mod.GetTypes().SelectMany(t => t.Methods).FirstOrDefault(
            m => m.Name == "RegisterTypeInIl2Cpp" && m.Parameters.Count == 2 && m.HasBody);
        if (reg == null) { Console.Error.WriteLine("[R141] x 找不到 RegisterTypeInIl2Cpp(Type,options)"); return 3; }
        if (reg.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && ((string)i.Operand ?? "").Contains(TAG)))
        {
            Console.WriteLine("[R141] 已插桩（幂等跳过）"); return 0;
        }

        int n = 0;
        // 快照所有目标指令(offset 从低到高)，逐个在其前面插 tag；插完不破坏链表。
        var targets = reg.Body.Instructions.Where(i =>
        {
            if (!(i.Operand is MethodReference mr)) return false;
            return mr.Name == "GetNativeClassPointer" || mr.Name == "Setup" ||
                   mr.Name == "NewClass" || mr.Name == "get_InstanceSize" ||
                   mr.Name == "il2cpp_class_value_size" ||
                   mr.Name == "CreateClassToken" || mr.Name == "SetClassInfo" ||
                   mr.Name == "SetNativeClassPointer";
        }).ToList();

        var il = reg.Body.GetILProcessor();
        foreach (var t in targets)
        {
            string name = (t.Operand as MethodReference).Name;
            InsertStage(il, t, name + "@" + t.Offset);
            n++;
        }

        Console.WriteLine("[R141] √ 阶段打点 " + n + " 处 (栈中立 ldstr+WriteLine)");
        string tmp = path + ".r141.tmp";
        mod.Write(tmp);
        mod.Dispose();
        System.IO.File.Copy(tmp, path, true);
        System.IO.File.Delete(tmp);
        Console.WriteLine("[R141] √ 已写回 (" + n + " 处)");
        return 0;
    }
}
