using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// [R206] Enum 默认值 override 恒 false（真机 BUILD=23820dc 崩溃根治）。
//
// 真机日志铁证（R205）：
//   not registered = 0（R205 image 别名映射已生效，NativeClassPtr 正确设上）
//   崩溃栈: Harmony.PatchAll -> CPS`1.cctor -> DoorsSystemType.cctor
//           -> Class_GetFieldDefaultValue_Hook:Hook <0x187> / <0x5b>
//   native: mono_field_get_value_object_checked -> cctor -> UnityFramework(假符号 DllCanUnloadNow)
//   [R158] fault页=0x1a9cc000, ldr x8,[x0] x0=0 SIGSEGV
//
// 根因（IL 实证）：Class_GetFieldDefaultValue_Hook.Hook 入口 call
//   EnumInjector.GetDefaultValueOverride(field, out V_0)：
//   - 命中(true) -> 走 enum override 分支 IL_10..58:
//       Wrap(field).get_Parent() -> ldind.i -> Wrap(class).get_ElementClass()
//       -> ldind.i -> Wrap -> get_ByValArg().get_TypePointer() -> stind.i
//     这条 native struct 解引用链在 iOS mono 反射路径下 field 指针是坏的 -> 解引用 0 崩。
//   - 未命中(false) -> 走 IL_59..72 Original(field,out) 原版 il2cpp 逻辑（PC 成功路径）。
//   两个 Hook 帧 = cctor 期多次触发/内联，非重复安装(ApplyHook 有 _isApplied 幂等守卫)。
//
// 修法（真修复·一处覆盖所有调用点·跨 AU 版本/设备/iOS·不碰用户模组·PC 行为保持）：
//   把 EnumInjector.GetDefaultValueOverride 改成恒返回 false（out 写 IntPtr.Zero）：
//     所有字段默认值都走 Class_GetFieldDefaultValue_Hook.Hook 的 Original 分支，
//     即原版 il2cpp Class::GetDefaultFieldValue —— 这正是 PC 上的正常成功路径。
//   enum override 是 Il2CppInterop 给"重映射 enum"用的增强，AU 游戏 enum 走原版
//   默认值即正确（值类型默认 0 / il2cpp 元数据默认值），不影响游戏逻辑。
//
// 幂等：若方法首条已是 ldc.i4.0（或已注入标记）则跳过。
// 原子写回：写 .r206tmp 再替换（避免 R78 截断 dll）。
// 栈平衡：ldarg.1(out&)->ldc.i4.0->conv.i->stind.i(写0) 消耗3压0；
//         ldc.i4.0 压1；ret 弹1(bool)。净入 1 出 1，平衡。original 无效码不再执行。
class PatchEnumDefaultOverride
{
    const string TYPE = "Il2CppInterop.Runtime.Injection.EnumInjector";
    const string GET  = "GetDefaultValueOverride";

    static AssemblyDefinition Load(string path) => AssemblyDefinition.ReadAssembly(path,
        new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true,
                               AssemblyResolver = new DefaultAssemblyResolver() });

    static int Main(string[] argv)
    {
        if (argv.Length < 1) { Console.Error.WriteLine("usage: patch_enum_default_override <Il2CppInterop.Runtime.dll>"); return 2; }
        string path = argv[0];
        if (!File.Exists(path)) { Console.Error.WriteLine("[r206] 文件不存在: " + path); return 2; }
        try
        {
            var asm = Load(path);
            var module = asm.MainModule;
            var t = module.GetTypes().FirstOrDefault(x => x.FullName == TYPE);
            if (t == null) throw new Exception("找不到 " + TYPE);

            var get = t.Methods.FirstOrDefault(x => x.Name == GET && x.HasBody);
            if (get == null) throw new Exception("找不到 " + GET + " 方法体");
            var ins = get.Body.Instructions;

            // 幂等：已是指定的 6 条恒 false 序列
            if (ins.Count == 6
                && ins[0].OpCode == OpCodes.Ldarg_1
                && ins[1].OpCode == OpCodes.Ldc_I4_0
                && ins[2].OpCode == OpCodes.Conv_I
                && ins[3].OpCode == OpCodes.Stind_I
                && ins[4].OpCode == OpCodes.Ldc_I4_0
                && ins[5].OpCode == OpCodes.Ret)
            {
                Console.WriteLine("[r206] 已恒返回 false，跳过（幂等）");
                asm.Dispose();
                return 0;
            }

            // 锚点断言：原始结构必须是 ldsfld(ConcurrentDictionary) ... callvirt TryGetValue ... ret
            // 确认参数签名 (IntPtr, out IntPtr) -> bool，避免改错重载
            if (get.Parameters.Count != 2 || get.ReturnType.FullName != "System.Boolean")
                throw new Exception("GetDefaultValueOverride 签名异常(非 IntPtr,out IntPtr -> bool)，拒绝盲改");
            if (ins.Count < 5 || ins[0].OpCode != OpCodes.Ldsfld
                || !ins.Any(i => i.OpCode == OpCodes.Callvirt
                             && i.Operand is MethodReference mr && mr.Name == "TryGetValue"))
                throw new Exception("GetDefaultValueOverride IL 锚点变了，拒绝盲改");

            // 替换方法体：out=0; return false
            var il = get.Body.GetILProcessor();
            il.Clear();
            il.Append(Instruction.Create(OpCodes.Ldarg_1));     // out IntPtr&
            il.Append(Instruction.Create(OpCodes.Ldc_I4_0));
            il.Append(Instruction.Create(OpCodes.Conv_I));      // IntPtr.Zero
            il.Append(Instruction.Create(OpCodes.Stind_I));     // out = 0
            il.Append(Instruction.Create(OpCodes.Ldc_I4_0));    // return false
            il.Append(Instruction.Create(OpCodes.Ret));
            get.Body.MaxStackSize = 8;
            get.Body.Variables.Clear();                          // 原 out 局部变量不再用
            get.Body.ExceptionHandlers.Clear();

            string tmp = path + ".r206tmp";
            asm.Write(tmp);
            asm.Dispose();
            File.Copy(tmp, path, true);
            File.Delete(tmp);
            Console.WriteLine("[r206] 完成：GetDefaultValueOverride 恒返回 false(out=0)");
            Console.WriteLine("[r206]   所有 enum 字段默认值走 Hook.Original 原版 il2cpp 逻辑（PC 成功路径）");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("[r206] !! 补丁失败: " + e); return 1; }
    }
}
