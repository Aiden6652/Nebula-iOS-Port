using System;
using System.Runtime.InteropServices;

// R144 (0降级真修): 根治 R138 ARM64 xref 解码器跨越函数边界读数据区产生野 target
//   （R143 真机 found=16、4 组重复值、t13=0x113033A40 跨段 19MB → dual-map 写野页 → SIGBUS/SIGSEGV）。
//   根因: 官方 JumpTargetsImpl 用 Iced x86 解码器, 靠 Mnemonic==Int3(0xCC, 函数间 padding) 停止扫描;
//         R138 移植到 ARM64 时只处理了 w==0(UDF), 漏了 ARM64 的函数间填充 NOP(0xD503201F)/BRK/HLT,
//         于是扫过 RET 之后的 padding 继续读进下一个函数的数据/字面量池, 随机 32 位碰巧匹配
//         B(0x14xxxxxx)/BL(0x94xxxxxx) 掩码 → 解出野 target → Harmony 把野地址当 hook 点 →
//         dual-map 写页到野页 → 跳过去 SIGBUS。
//   R144 修法(对齐官方语义 + ARM64 特化, 0降级·跨版本/设备/iOS):
//     1) padding 终止: 连续 NOP>=2 或单条 BRK/HLT/UDF 即 break(等价于官方 Int3);
//     2) 扫描窗口 1000 → 256 字节(64 条 ARM64 指令), 覆盖典型 thunk/prologue 足够, 大幅降低扫进数据区概率;
//     3) target 校验: 4 字节对齐 + 相对 pc 偏移在 ±128MB(ARM64 imm26 合法范围) + 去重;
//     4) 保留官方 firstFlowControl(首条无条件 B 即停) 与恒>=1 回退。
//   纯托管(位运算), Marshal.ReadInt32 只读指令字本身, 不读 target 指向的内存 → 无 native SIGBUS 风险。
//   PC/Win: 分发器 IsArm64()==false 走 JumpTargetsX86, 本文件不参与, 字节级零变化。
namespace NebulaArm64Xref
{
    public static class Arm64Xref
    {
        const int SCAN_BYTES = 256; // R144: 1000 → 256（64 条指令），够覆盖 thunk 又不扫进数据区
        const long MAX_BRANCH = 128L * 1024 * 1024; // ARM64 imm26 B/BL 有符号 ±128MB

        public static bool IsArm64()
        {
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        }

        // 代码页上判定架构，不依赖 iOS 上可能返回 Unknown 的 RuntimeInformation.ProcessArchitecture。
        public static bool LooksArm64(IntPtr code)
        {
            int hits = 0;
            try
            {
                for (int off = 0; off + 4 <= 64; off += 4)
                {
                    uint w = (uint)Marshal.ReadInt32(code, off);
                    if (w == 0u) break;
                    bool arm =
                        ((w & 0x7C000000u) == 0x14000000u) ||
                        ((w & 0x7E000000u) == 0x34000000u) ||
                        ((w & 0x7E000000u) == 0x36000000u) ||
                        ((w & 0x9F000000u) == 0x90000000u) ||
                        ((w & 0xFFC00000u) == 0xF9400000u) ||
                        ((w & 0x7F800000u) == 0x11000000u) ||
                        ((w & 0xFFFFFC1Fu) == 0xD65F0000u) ||
                        ((w & 0xFFFFFC1Fu) == 0xD61F0000u);
                    if (arm) { hits++; if (hits >= 2) break; }
                }
            }
            catch { }
            return hits >= 2;
        }

        // 返回 code 处 ARM64 thunk 的 near-branch 跳转目标列表。
        // R144: 加 padding 终止 + target 校验/去重, 杜绝 R138 跨函数边界读数据区的野 target。
        public static IntPtr[] Scan(IntPtr code, bool useXref)
        {
            IntPtr[] targets = new IntPtr[64];
            int n = 0;
            long codeLong = code.ToInt64();
            bool firstFlowControl = true;
            int nopRun = 0;
            try
            {
                for (int off = 0; off + 4 <= SCAN_BYTES; off += 4)
                {
                    uint w = (uint)Marshal.ReadInt32(code, off);
                    long pc = codeLong + off;

                    // ---- padding 终止（对齐官方 Int3 语义）----
                    if (w == 0u) break; // UDF #0, R138 已有
                    // BRK (0xD4200000..0xD43FFFFF) / HLT (0xD4400000..0xD45FFFFF): 断点/停机 → 函数边界
                    if ((w & 0xFFE0001Fu) == 0xD4200000u || (w & 0xFFE0001Fu) == 0xD4400000u) break;
                    // NOP = 0xD503201F: 单条可能是函数内对齐, 连续 >=2 视为函数间 padding → break
                    if (w == 0xD503201Fu) { nopRun++; if (nopRun >= 2) break; continue; }
                    nopRun = 0;

                    // ---- B (0x14000000, imm26): UnconditionalBranch ----
                    if ((w & 0xFC000000u) == 0x14000000u)
                    {
                        long o = signExtendImm26(w);
                        addTarget(targets, ref n, pc, o);
                        if (firstFlowControl) break; // 官方: 首条无条件跳即停
                        continue;
                    }

                    // ---- BL (0x94000000, imm26): Call ----
                    if ((w & 0xFC000000u) == 0x94000000u)
                    {
                        long o = signExtendImm26(w);
                        addTarget(targets, ref n, pc, o);
                        firstFlowControl = false;
                        continue;
                    }

                    // CBZ / CBNZ / TBZ / TBNZ: ConditionalBranch → 不 yield
                    if ((w & 0x7E000000u) == 0x34000000u || (w & 0x7E000000u) == 0x35000000u ||
                        (w & 0x7E000000u) == 0x36000000u || (w & 0x7E000000u) == 0x37000000u)
                    {
                        firstFlowControl = false;
                        continue;
                    }

                    // BR / BLR (寄存器间接跳): 官方不 yield
                    if ((w & 0xFFFFFC1Fu) == 0xD61F0000u || (w & 0xFFFFFC1Fu) == 0xD63F0000u)
                    {
                        firstFlowControl = false;
                        continue;
                    }

                    // RET: Return → break
                    if ((w & 0xFFFFFC1Fu) == 0xD65F0000u) break;

                    // 其它指令 = FlowControl.Next: 不 yield, 不改 firstFlowControl
                }
            }
            catch { }

            if (n == 0)
            {
                targets[0] = code;
                n = 1;
            }

            IntPtr[] result = new IntPtr[n];
            for (int i = 0; i < n; i++) result[i] = targets[i];

            try
            {
                string line = "[R144-XREF] code=0x" + code.ToInt64().ToString("X") + " found=" + n.ToString();
                for (int i = 0; i < n; i++)
                    line += " t" + i.ToString() + "=0x" + result[i].ToInt64().ToString("X");
                Console.WriteLine(line);
            }
            catch { }
            return result;
        }

        // imm26 有符号扩展: bit25 为符号位, 左移 2 位后符号扩展到 64 位。
        static long signExtendImm26(uint w)
        {
            long o = (long)(w & 0x03FFFFFFu) << 2;
            if ((w & 0x02000000u) != 0u) o |= ~0x0FFFFFFF;
            return o;
        }

        // R144 target 校验: 4 字节对齐 + 相对 pc 在 ±128MB + 去重(避免 Single() 因重复抛)。
        static void addTarget(IntPtr[] targets, ref int n, long pc, long o)
        {
            if (o < -MAX_BRANCH || o > MAX_BRANCH) return; // 解码溢出/非法远跳, 丢弃
            long t = pc + o;
            if (t == 0 || (t & 3L) != 0L) return;           // 空指针/非 4 字节对齐, 丢弃
            for (int i = 0; i < n; i++)
                if (targets[i].ToInt64() == t) return;      // 去重
            if (n < targets.Length) targets[n++] = (IntPtr)t;
        }
    }
}
