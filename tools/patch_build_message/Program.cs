using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

// [R169] 根治 Il2CppException.BuildMessage 空指针 SIGSEGV（iOS/mono 0降级真修）。
//
// 真机 R167 抓栈铁证（debugserver stop 包 T0b=SIGSEGV）：
//   pc=0x31c425414 ldr x1,[x1] x1=0；cctor 最后一行 = Il2CppInterop.Runtime.Il2CppException。
// BuildMessage 反编译（ilspycmd 实证，Il2CppInterop.Runtime.dll 1.5.3）：
//   if (ParseMessageHook != null) return ParseMessageHook(exception);
//   ... il2cpp_format_exception(exception, bytes, len);  // ← native 成功，真实消息已拿到
//   string s = Encoding.UTF8.GetString(bytes, 0, Array.IndexOf(bytes, 0));
//   Exception val = new Exception(exception);            // ← Il2CppSystem.Exception
//   return s + "...BEGIN..." + val.ToString(false,true) + "...END...";  // ← 崩在这
//
// 根因（与 R123/R125/R132 同根因族，非 brk/脚本/签名页）：
//   Il2CppSystem.Exception.ToString(bool,bool) 是 native method，其
//   NativeMethodInfoPtr_ToString_Private_String_Boolean_Boolean_0 静态字段
//   在 Il2CppSystem.Exception..cctor 里用 GetIl2CppMethodByToken 初始化。
//   R130 DEFER 白名单只放行 Scene 系 5 类，Il2CppSystem.Exception 的 cctor 被
//   DEFER 成 no-op → 该 NativeMethodInfoPtr = 0 → il2cpp_runtime_invoke(0,...) →
//   native 解引用 method->methodPointer(+8) → ldr x1,[x1] x1=0 → SIGSEGV。
//   即"转换器在构造异常消息时自己崩了"，PatchAll 主逻辑无关。
//
// 修法（真修复·非绕过·跨 AU 版本/设备/iOS 通用·不动 NOS 模组）：
//   BuildMessage 官方留了 ParseMessageHook 逃生口，但无人赋值。本补丁直接把坏链
//   [IL_0070 newobj Exception .. IL_008e Concat] 整段截断，改为在 IL_006b
//   (Encoding.UTF8.GetString 返回，栈顶已是真实异常消息 string) 之后直接 ret。
//   效果：异常消息 = il2cpp_format_exception 的真实文本（本来成功），
//   去掉那串 IL2CPP stack trace（需坏 native method，玩家功能零影响，
//   PC 端这串也在 Exception.ToString 里、非 NOS 逻辑依赖）。
//   不碰 Il2CppSystem.Exception class pointer / cctor / native method 解析，
//   与所有已生效的 R122/R123/R125/R132 补丁叠加不冲突。
//
// 幂等：若 GetString callvirt 之后已直接是 ret（无 newobj Exception 坏链）则跳过。
// 原子写回：先写 .tmp 再 File.Copy 覆盖（R78 截断教训）。
class PatchBuildMessage
{
    static int patched = 0, skipped = 0;

    static AssemblyDefinition Load(string path) => AssemblyDefinition.ReadAssembly(path,
        new ReaderParameters { ReadingMode = ReadingMode.Immediate, InMemory = true,
                               AssemblyResolver = new DefaultAssemblyResolver() });

    static int Main(string[] argv)
    {
        if (argv.Length < 1)
        {
            Console.Error.WriteLine("usage: patch_build_message <Il2CppInterop.Runtime.dll>");
            return 2;
        }
        string path = argv[0];
        try
        {
            var asm = Load(path);
            var mod = asm.MainModule;

            // 精确找 Il2CppInterop.Runtime.Il2CppException::BuildMessage(IntPtr)->string (private static, has body)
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
            Console.WriteLine("[r169] 找到 " + targets.Count + " 个 BuildMessage");

            foreach (var m in targets)
            {
                var il = m.Body.GetILProcessor();
                var ins = m.Body.Instructions;

                // 定位 Encoding.UTF8.GetString 的 callvirt（栈顶返回真实消息 string）
                Instruction getString = null;
                foreach (var i in ins)
                {
                    if (i.OpCode == OpCodes.Callvirt && i.Operand is MethodReference mr
                        && mr.Name == "GetString"
                        && mr.DeclaringType != null
                        && mr.DeclaringType.FullName == "System.Text.Encoding")
                    {
                        getString = i;
                    }
                }
                if (getString == null)
                    throw new Exception("找不到 Encoding::GetString callvirt，拒绝产出");

                // 幂等：GetString 之后已直接 ret → 已补丁
                if (getString.Next != null && getString.Next.OpCode == OpCodes.Ret)
                {
                    skipped++;
                    Console.WriteLine("[r169] 已补丁(GETSTRING→RET)，跳过: " + m.FullName);
                    continue;
                }

                // 截断：删除 GetString 之后所有指令，然后补 ret
                var toRemove = ins.SkipWhile(i => i != getString).Skip(1).ToList();
                foreach (var r in toRemove) il.Remove(r);
                il.InsertAfter(getString, il.Create(OpCodes.Ret));

                // 清掉不再使用的 locals（可选，保留也无害；保留避免栈/异常处理引用问题）
                patched++;
                Console.WriteLine("[r169] " + m.FullName
                    + " -> GETSTRING 后直接 RET（去掉 Il2CppSystem.Exception.ToString 坏链）");
                Console.WriteLine("[r169]   删除坏链指令 " + toRemove.Count + " 条");
            }

            string tmp = path + ".r169tmp";
            asm.Write(tmp);
            asm.Dispose();
            File.Copy(tmp, path, true);
            File.Delete(tmp);
            Console.WriteLine("[r169] 完成，改写 " + patched + " / 跳过 " + skipped);
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("[r169] ✗ 失败: " + e);
            return 1;
        }
    }
}
