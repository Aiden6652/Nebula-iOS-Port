using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// [R150] BepInEx.Core 注入 Version.Parse 兼容性 patch（HarmonyX prefix，幂等，原子写回）。
//
// 真机铁证（iOS LogOutput.log）：GamePatch.TORGamePatch..cctor()
//   -> Version.Parse("0.0.1+00d126c2...") -> FormatException -> 插件加载失败。
//   同一 dll 在 PC（Unity Mono corelib 宽容 '+metadata'）成功加载。
//   corelib 是 mixed-mode dll，Cecil 无法写回 -> 不改它本体；模组 dll 一字节不动。
//
// 修法（真修复·加载器侧·语义对齐 PC·跨插件通用）：
//   在 BepInEx.Core 注入类型 NebulaVersionCompat：
//     - Prefix(ref string input)：按 semver 规范截掉 '+' 及后段 build metadata
//     - Install()：用 HarmonyX 把 Prefix 挂到 System.Version.Parse(string)
//   在 BaseChainloader`1.Execute()（所有插件加载前）入口注入 Install() 调用。
//   桌面验证（HarmonyX 2.10.2/.NET6）：patch 前 FormatException，patch 后 =0.0.1。
//   对无 '+' 的正常版本号零影响；一次修复所有带 hash 版本号的插件。
// 幂等：BepInEx.Core 已有 NebulaVersionCompat 类型则跳过。
class PatchVersionCompat
{
    static AssemblyDefinition Load(string p) => AssemblyDefinition.ReadAssembly(p,
        new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true,
                               AssemblyResolver = new DefaultAssemblyResolver() });
    static void Save(AssemblyDefinition asm, string p)
    {
        string tmp = p + ".vpcompat.tmp";
        asm.Write(tmp); asm.Dispose();
        File.Copy(tmp, p, true); File.Delete(tmp);
    }

    static int Main(string[] argv)
    {
        if (argv.Length < 1) { Console.Error.WriteLine("usage: patch_version_compat <BepInEx.Core.dll>"); return 2; }
        string path = argv[0];
        if (!File.Exists(path)) { Console.Error.WriteLine("[r150] 文件不存在: " + path); return 2; }
        try
        {
            var asm = Load(path);
            var mod = asm.MainModule;
            if (mod.Types.Any(t => t.Name == "NebulaVersionCompat"))
            { Console.WriteLine("[r150] 已补丁过，跳过"); return 0; }

            // scope：BepInEx.Core 是 netstandard 编译，BCL 类型走 netstandard；Harmony 走 0Harmony
            var nsRef = mod.AssemblyReferences.FirstOrDefault(r => r.Name == "netstandard")
                     ?? mod.AssemblyReferences.First(r => r.Name == "System.Runtime" || r.Name == "mscorlib");
            var hmRef = mod.AssemblyReferences.FirstOrDefault(r => r.Name == "0Harmony")
                     ?? new AssemblyNameReference("0Harmony", new Version(2, 10, 0, 0));
            if (!mod.AssemblyReferences.Any(r => r.Name == "0Harmony")) mod.AssemblyReferences.Add(hmRef);
            var voidT = mod.TypeSystem.Void;
            var strT = mod.TypeSystem.String;
            var intT = mod.TypeSystem.Int32;
            var boolT = mod.TypeSystem.Boolean;
            Func<string,string,TypeReference> bt = (ns, n) => new TypeReference(ns, n, mod, nsRef); // BCL
            Func<string,string,TypeReference> ht = (ns, n) => new TypeReference(ns, n, mod, hmRef); // Harmony

            var typeT = bt("System", "Type");
            var versionT = bt("System", "Version");
            var methodInfoT = bt("System.Reflection", "MethodInfo");
            var harmonyT = ht("HarmonyLib", "Harmony");
            var harmonyMethodT = ht("HarmonyLib", "HarmonyMethod");

            // BCL 方法引用用 ImportReference 生成精确签名（避免手造 RuntimeTypeHandle scope 错配）
            var getTypeFromHandle = mod.ImportReference(typeof(Type).GetMethod("GetTypeFromHandle"));
            var typeGetMethodArr = mod.ImportReference(typeof(Type).GetMethod("GetMethod", new[]{typeof(string), typeof(System.Type[])}));
            var typeGetMethodStr = mod.ImportReference(typeof(Type).GetMethod("GetMethod", new[]{typeof(string)}));
            var indexOf = mod.ImportReference(typeof(string).GetMethod("IndexOf", new[]{typeof(char)}));
            var substring = mod.ImportReference(typeof(string).GetMethod("Substring", new[]{typeof(int), typeof(int)}));
            var hmCtor = new MethodReference(".ctor", voidT, harmonyMethodT) { HasThis = true };
            hmCtor.Parameters.Add(new ParameterDefinition(methodInfoT));
            var harmonyCtor = new MethodReference(".ctor", voidT, harmonyT) { HasThis = true };
            harmonyCtor.Parameters.Add(new ParameterDefinition(strT));
            var harmonyPatch = new MethodReference("Patch", methodInfoT, harmonyT) { HasThis = true };
            harmonyPatch.Parameters.Add(new ParameterDefinition(bt("System.Reflection", "MethodBase")));
            harmonyPatch.Parameters.Add(new ParameterDefinition(harmonyMethodT)); // prefix
            harmonyPatch.Parameters.Add(new ParameterDefinition(harmonyMethodT)); // postfix
            harmonyPatch.Parameters.Add(new ParameterDefinition(harmonyMethodT)); // transpiler
            harmonyPatch.Parameters.Add(new ParameterDefinition(harmonyMethodT)); // finalizer
            harmonyPatch.Parameters.Add(new ParameterDefinition(harmonyMethodT)); // reverse

            var compat = new TypeDefinition("Nebula", "NebulaVersionCompat",
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
                mod.TypeSystem.Object);

            // ---- static void Prefix(ref string input) ----
            var prefix = new MethodDefinition("Prefix",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, voidT);
            prefix.Parameters.Add(new ParameterDefinition("input", ParameterAttributes.None, new ByReferenceType(strT)));
            var idxVar = new VariableDefinition(intT); prefix.Body.Variables.Add(idxVar);
            prefix.Body.InitLocals = true;
            var pl = prefix.Body.GetILProcessor();
            var pret = Instruction.Create(OpCodes.Ret);
            pl.Append(Instruction.Create(OpCodes.Ldarg_0));
            pl.Append(Instruction.Create(OpCodes.Ldind_Ref));
            pl.Append(Instruction.Create(OpCodes.Ldc_I4_S, (sbyte)'+'));
            pl.Append(Instruction.Create(OpCodes.Callvirt, indexOf));
            pl.Append(Instruction.Create(OpCodes.Stloc, idxVar));
            pl.Append(Instruction.Create(OpCodes.Ldloc, idxVar));
            pl.Append(Instruction.Create(OpCodes.Ldc_I4_0));
            pl.Append(Instruction.Create(OpCodes.Blt_S, pret));
            pl.Append(Instruction.Create(OpCodes.Ldarg_0));
            pl.Append(Instruction.Create(OpCodes.Ldarg_0));
            pl.Append(Instruction.Create(OpCodes.Ldind_Ref));
            pl.Append(Instruction.Create(OpCodes.Ldc_I4_0));
            pl.Append(Instruction.Create(OpCodes.Ldloc, idxVar));
            pl.Append(Instruction.Create(OpCodes.Callvirt, substring));
            pl.Append(Instruction.Create(OpCodes.Stind_Ref));
            pl.Append(pret);

            // ---- static void Install() ----
            var install = new MethodDefinition("Install",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, voidT);
            var m0 = new VariableDefinition(methodInfoT);
            var m1 = new VariableDefinition(harmonyMethodT);
            var m2 = new VariableDefinition(harmonyT);
            install.Body.Variables.Add(m0); install.Body.Variables.Add(m1); install.Body.Variables.Add(m2);
            install.Body.InitLocals = true;
            var il = install.Body.GetILProcessor();
            // target = typeof(Version).GetMethod("Parse", new[]{typeof(string)})
            il.Append(Instruction.Create(OpCodes.Ldtoken, versionT));
            il.Append(Instruction.Create(OpCodes.Call, getTypeFromHandle));
            il.Append(Instruction.Create(OpCodes.Ldstr, "Parse"));
            il.Append(Instruction.Create(OpCodes.Ldc_I4_1));
            il.Append(Instruction.Create(OpCodes.Newarr, typeT));
            il.Append(Instruction.Create(OpCodes.Dup));
            il.Append(Instruction.Create(OpCodes.Ldc_I4_0));
            il.Append(Instruction.Create(OpCodes.Ldtoken, strT));
            il.Append(Instruction.Create(OpCodes.Call, getTypeFromHandle));
            il.Append(Instruction.Create(OpCodes.Stelem_Ref));
            il.Append(Instruction.Create(OpCodes.Callvirt, typeGetMethodArr));
            il.Append(Instruction.Create(OpCodes.Stloc, m0));
            // prefix HarmonyMethod: new HarmonyMethod(typeof(NebulaVersionCompat).GetMethod("Prefix"))
            var compatTypeRef = new TypeReference("Nebula", "NebulaVersionCompat", mod, mod);
            il.Append(Instruction.Create(OpCodes.Ldtoken, compatTypeRef));
            il.Append(Instruction.Create(OpCodes.Call, getTypeFromHandle));
            il.Append(Instruction.Create(OpCodes.Ldstr, "Prefix"));
            il.Append(Instruction.Create(OpCodes.Callvirt, typeGetMethodStr));
            il.Append(Instruction.Create(OpCodes.Newobj, hmCtor));
            il.Append(Instruction.Create(OpCodes.Stloc, m1));
            // new Harmony("nebula.versioncompat")
            il.Append(Instruction.Create(OpCodes.Ldstr, "nebula.versioncompat"));
            il.Append(Instruction.Create(OpCodes.Newobj, harmonyCtor));
            il.Append(Instruction.Create(OpCodes.Stloc, m2));
            // h.Patch(target, prefix, null, null, null, null); pop
            il.Append(Instruction.Create(OpCodes.Ldloc, m2));
            il.Append(Instruction.Create(OpCodes.Ldloc, m0));
            il.Append(Instruction.Create(OpCodes.Ldloc, m1));
            il.Append(Instruction.Create(OpCodes.Ldnull));
            il.Append(Instruction.Create(OpCodes.Ldnull));
            il.Append(Instruction.Create(OpCodes.Ldnull));
            il.Append(Instruction.Create(OpCodes.Ldnull));
            il.Append(Instruction.Create(OpCodes.Callvirt, harmonyPatch));
            il.Append(Instruction.Create(OpCodes.Pop));
            il.Append(Instruction.Create(OpCodes.Ret));
            compat.Methods.Add(prefix);
            compat.Methods.Add(install);
            mod.Types.Add(compat);

            // Execute() 入口注入 Install()
            var chain = mod.Types.FirstOrDefault(t => t.Name.StartsWith("BaseChainloader"));
            var exec = chain?.Methods.FirstOrDefault(m => m.Name == "Execute" && !m.HasParameters);
            if (exec == null || !exec.HasBody) { Console.Error.WriteLine("[r150] 找不到 BaseChainloader.Execute()"); return 3; }
            var eil = exec.Body.GetILProcessor();
            eil.InsertBefore(exec.Body.Instructions[0], Instruction.Create(OpCodes.Call, install));

            Save(asm, path);
            Console.WriteLine("[r150] ✓ 注入 NebulaVersionCompat(Prefix+Install) + Execute()入口 Install()");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine("[r150] ✗ " + e); return 4; }
    }
}
