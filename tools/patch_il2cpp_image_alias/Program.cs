using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// [R205] GetIl2CppClass image 名别名解析（真机 BUILD=8855bcc 崩溃根治）。
//
// 真机日志铁证：
//   [Error:Il2CppInterop] Assembly Il2Cppmscorlib.dll is not registered in il2cpp   (x6)
//   [Error:Il2CppInterop] Assembly System.Private.CoreLib.dll is not registered in il2cpp
//   崩溃栈: DoorsSystemType.cctor -> GetIl2CppField(0) -> il2cpp_class_get_field_from_name(0)
//           -> Class_GetFieldDefaultValue_Hook -> MetadataCache...Hook -> ldr x8,[x0] x0=0 SIGSEGV
//
// 根因：IL2CPP.ourImagesMap 的 key 来自 il2cpp_image_get_name_()（真实 image 名，
//   如 "mscorlib.dll"），但 interop 包装程序集的 cctor 调用
//   GetIl2CppClass("Il2Cppmscorlib.dll", ns, name) 传的是【包装名】（带 Il2Cpp 前缀）。
//   两者对不上 -> Dictionary.TryGetValue 失败 -> GetIl2CppClass 返回 IntPtr.Zero
//   -> NativeClassPtr=0 -> GetIl2CppField(0) -> native 解引用野指针 SIGSEGV。
//
// 修法（真修复·一处覆盖所有调用点·跨 AU 版本/设备/iOS·不碰用户模组）：
//   ① 注入静态方法 IL2CPP.NebulaResolveImageName(string name)：
//        - name 以 "Il2Cpp" 开头 -> 剥掉前缀（Il2Cppmscorlib.dll -> mscorlib.dll）
//        - name == "System.Private.CoreLib.dll" -> "mscorlib.dll"（.NET Core facade 映射）
//        - 其余原样返回
//   ② 在 GetIl2CppClass 里紧跟 ldsfld ourImagesMap 之后的 ldarg.0（key）后插一条
//      call NebulaResolveImageName，使 TryGetValue 用【解析后的真实名】查表。
//   这样所有 cctor（CPS<T>、各 wrapper 类）传包装名都能命中，NativeClassPtr 正确设上。
//
// 幂等：已有 NebulaResolveImageName 方法则跳过。
// 原子写回：写 .r205tmp 再替换（避免 R78 截断 dll）。
// 栈平衡：helper 每条 ret 恰好 1 个 string；调用点 ldarg.0(push name)->call(pop1/push1)
//         净栈不变，原 TryGetValue 的 out V_0 与后续逻辑零改动。
class PatchIl2cppImageAlias
{
    const string TYPE = "Il2CppInterop.Runtime.IL2CPP";
    const string GET = "GetIl2CppClass";
    const string HELPER = "NebulaResolveImageName";

    static AssemblyDefinition Load(string path) => AssemblyDefinition.ReadAssembly(path,
        new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true,
                               AssemblyResolver = new DefaultAssemblyResolver() });

    static MethodDefinition BuildHelper(ModuleDefinition module)
    {
        var m = new MethodDefinition(HELPER,
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
            module.TypeSystem.String);
        m.Parameters.Add(new ParameterDefinition("name", ParameterAttributes.None, module.TypeSystem.String));

        var startsWith = module.ImportReference(typeof(string).GetMethod("StartsWith", new[] { typeof(string) }));
        var substring  = module.ImportReference(typeof(string).GetMethod("Substring", new[] { typeof(int) }));
        var equals     = module.ImportReference(typeof(string).GetMethod("Equals", new[] { typeof(string), typeof(string) }));

        var il = m.Body.GetILProcessor();
        // 跳转目标（先创建指令对象再 Append，Cecil 自动算 offset；用长跳转避免 short 越界）
        var checkCore = Instruction.Create(OpCodes.Ldarg_0);
        var retOrig   = Instruction.Create(OpCodes.Ldarg_0);

        il.Append(Instruction.Create(OpCodes.Ldarg_0));
        il.Append(Instruction.Create(OpCodes.Brfalse, retOrig));            // name==null -> 原样返回
        il.Append(Instruction.Create(OpCodes.Ldarg_0));
        il.Append(Instruction.Create(OpCodes.Ldstr, "Il2Cpp"));
        il.Append(Instruction.Create(OpCodes.Callvirt, startsWith));
        il.Append(Instruction.Create(OpCodes.Brfalse, checkCore));          // 无前缀 -> 查 CoreLib facade
        il.Append(Instruction.Create(OpCodes.Ldarg_0));
        il.Append(Instruction.Create(OpCodes.Ldc_I4_6));                    // "Il2Cpp".Length == 6
        il.Append(Instruction.Create(OpCodes.Callvirt, substring));
        il.Append(Instruction.Create(OpCodes.Ret));                         // 返回剥前缀后的名字
        // checkCore: name == "System.Private.CoreLib.dll" ?
        il.Append(checkCore);
        il.Append(Instruction.Create(OpCodes.Ldstr, "System.Private.CoreLib.dll"));
        il.Append(Instruction.Create(OpCodes.Call, equals));                 // static string.Equals(s1,s2)
        il.Append(Instruction.Create(OpCodes.Brfalse, retOrig));
        il.Append(Instruction.Create(OpCodes.Ldstr, "mscorlib.dll"));
        il.Append(Instruction.Create(OpCodes.Ret));
        // retOrig: 原样返回 name
        il.Append(retOrig);
        il.Append(Instruction.Create(OpCodes.Ret));
        return m;
    }

    static int Main(string[] argv)
    {
        if (argv.Length < 1) { Console.Error.WriteLine("usage: patch_il2cpp_image_alias <Il2CppInterop.Runtime.dll>"); return 2; }
        string path = argv[0];
        if (!File.Exists(path)) { Console.Error.WriteLine("[r205] 文件不存在: " + path); return 2; }
        try
        {
            var asm = Load(path);
            var module = asm.MainModule;
            var t = module.GetTypes().FirstOrDefault(x => x.FullName == TYPE);
            if (t == null) throw new Exception("找不到 " + TYPE);

            // 幂等
            if (t.Methods.Any(x => x.Name == HELPER))
            {
                Console.WriteLine("[r205] 已有 " + HELPER + "，跳过（幂等）");
                asm.Dispose();
                return 0;
            }

            var get = t.Methods.FirstOrDefault(x => x.Name == GET && x.Parameters.Count == 3 && x.HasBody);
            if (get == null) throw new Exception("找不到 " + GET + "(string,string,string) 方法体");

            var ins = get.Body.Instructions;
            // 定位: ldsfld ourImagesMap ; ldarg.0  —— 在 ldarg.0 后插 call helper
            int insertAfter = -1;
            for (int i = 0; i < ins.Count - 1; i++)
            {
                if (ins[i].OpCode == OpCodes.Ldsfld
                    && ins[i].Operand is FieldReference fr && fr.Name == "ourImagesMap"
                    && ins[i + 1].OpCode == OpCodes.Ldarg_0)
                { insertAfter = i + 1; break; }
            }
            if (insertAfter < 0) throw new Exception("找不到 ldsfld ourImagesMap + ldarg.0 锚点，IL 结构变了，拒绝盲改");

            // 结构断言：ldarg.0 后必须紧跟 ldloca + callvirt TryGetValue（确认是 key 入参）
            var a = ins[insertAfter + 1];
            var b = ins[insertAfter + 2];
            if (a.OpCode != OpCodes.Ldloca && a.OpCode != OpCodes.Ldloca_S)
                throw new Exception("ldarg.0 后不是 ldloca，锚点可疑，拒绝盲改");
            if (b.OpCode != OpCodes.Callvirt || !(b.Operand is MethodReference mr) || mr.Name != "TryGetValue")
                throw new Exception("ldloca 后不是 TryGetValue，锚点可疑，拒绝盲改");

            var helper = BuildHelper(module);
            t.Methods.Add(helper);

            var il = get.Body.GetILProcessor();
            il.InsertAfter(ins[insertAfter], Instruction.Create(OpCodes.Call, helper));

            string tmp = path + ".r205tmp";
            asm.Write(tmp);
            asm.Dispose();
            File.Copy(tmp, path, true);
            File.Delete(tmp);
            Console.WriteLine("[r205] 完成：注入 " + HELPER + "，GetIl2CppClass 查表前解析 image 别名");
            Console.WriteLine("[r205]   Il2Cppmscorlib.dll -> mscorlib.dll");
            Console.WriteLine("[r205]   System.Private.CoreLib.dll -> mscorlib.dll");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("[r205] !! 补丁失败: " + e); return 1; }
    }
}
