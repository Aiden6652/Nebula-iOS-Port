// ============================================================================
// StikDebug Script — Nebula iOS brk #0x70 签名页代写 handler
// ============================================================================
// 用途：配合 R162 的 libnebula_standard.dylib，让 Il2CppInterop 的 inline hook
//       能写进 UnityFramework 的签名 __TEXT 页（iOS 18.4+/26 上 app 自己写不了）。
//
// 原理：dylib 的 DobbyCodePatch 不再自己 vm_write/vm_protect，而是发 brk #0x70
//       陷入本脚本。本脚本跑在 debugserver 侧（持 com.apple.private.cs.debugger），
//       用 GDB RSP 的 M 命令把 buffer 字节写回目标地址 —— 发起者是调试器，
//       TXM 放行，且页权限全程不变（RX 写进去仍是 RX），无 prot=0 死页/SIGBUS。
//
// 寄存器约定（AAPCS64，nebula_break_write(dest,x0; src,x1; bytes,x2)）：
//   x0 = dest  目标地址（签名页里的 hook 点）
//   x1 = src   源地址（进程内 Dobby 生成的字节，本脚本用 m 命令读回）
//   x2 = bytes 字节数
//   pc+4 跳过 brk 本身继续执行。
//
// 用法：
//   1. StikDebug → Scripts → 导入本文件
//   2. 为 Among Us 启用 JIT 时挂载本脚本（不是 Geode.js）
//   3. 启动游戏前设环境变量 NEBULA_BRK=1（见 README_R162.md）
//      —— 不设则 dylib 走旧写页路径，本脚本不会被触发，行为与旧版一致。
//
// 本脚本基于 StikDebug 官方 Geode.js 的 brk #0x70 handler，去掉了 Geode 专用的
// 0x69(JIT mapping)/0x71(detach) 分支，只保留写内存。
// ============================================================================

function littleEndianHexStringToNumber(hexStr) {
	const bytes = [];
	for (let i = 0; i < hexStr.length; i += 2) {
		bytes.push(parseInt(hexStr.substr(i, 2), 16));
	}
	let num = 0n;
	for (let i = 4; i >= 0; i--) {          // iOS 用户态地址最高字节为 0，读 5 字节足够
		num = (num << 8n) | BigInt(bytes[i]);
	}
	return num;
}

function numberToLittleEndianHexString(num) {
	const bytes = [];
	for (let i = 0; i < 5; i++) {
		bytes.push(Number(num & 0xFFn));
		num >>= 8n;
	}
	while (bytes.length < 8) bytes.push(0);
	return bytes.map(b => b.toString(16).padStart(2, '0')).join('');
}

function littleEndianHexToU32(hexStr) {
	return parseInt(hexStr.match(/../g).reverse().join(''), 16);
}

function extractBrkImmediate(u32) {
	return (u32 >> 5) & 0xFFFF;
}

let pid = get_pid();
log(`[Nebula] pid = ${pid}`);
let attachResponse = send_command(`vAttach;${pid.toString(16)}`);
log(`[Nebula] attach = ${attachResponse}`);

let validPatches = 0;
let invalidBreakpoints = 0;
const CHUNK_SIZE = 0x4000n;   // 16KB，和 dylib 侧 kBrkChunk 对齐；大块会卡死 app

while (invalidBreakpoints < 10) {
	let brkResponse = send_command(`c`);   // 继续执行，直到下一个 stop（brk #0x70）

	let tidMatch = /T[0-9a-f]+thread:(?<tid>[0-9a-f]+);/.exec(brkResponse);
	let tid = tidMatch ? tidMatch.groups['tid'] : null;
	let pcMatch = /20:(?<reg>[0-9a-f]{16});/.exec(brkResponse);
	let pc = pcMatch ? pcMatch.groups['reg'] : null;
	let x0Match = /00:(?<reg>[0-9a-f]{16});/.exec(brkResponse);
	let x0 = x0Match ? x0Match.groups['reg'] : null;
	let x1Match = /01:(?<reg>[0-9a-f]{16});/.exec(brkResponse);
	let x1 = x1Match ? x1Match.groups['reg'] : null;
	let x2Match = /02:(?<reg>[0-9a-f]{16});/.exec(brkResponse);
	let x2 = x2Match ? x2Match.groups['reg'] : null;

	if (!tid || !pc || !x0 || !x1 || !x2) {
		log(`[Nebula] 寄存器不全 tid=${tid} pc=${pc} x0=${x0} x1=${x1} x2=${x2}`);
		invalidBreakpoints++;
		continue;
	}

	const pcNum   = littleEndianHexStringToNumber(pc);
	const destNum = littleEndianHexStringToNumber(x0);
	const srcNum  = littleEndianHexStringToNumber(x1);
	const sizeNum = littleEndianHexStringToNumber(x2);

	// 确认确实是 brk #0x70（不是别的 breakpoint 误入）
	let instrResp = send_command(`m${pcNum.toString(16)},4`);
	let brkImm = extractBrkImmediate(littleEndianHexToU32(instrResp));
	if (brkImm !== 0x70) {
		log(`[Nebula] 非 0x70 breakpoint (imm=0x${brkImm.toString(16)})，跳过`);
		invalidBreakpoints++;
		continue;
	}
	invalidBreakpoints = 0;

	log(`[Nebula] patch #${validPatches + 1}: dest=0x${destNum.toString(16)} src=0x${srcNum.toString(16)} size=0x${sizeNum.toString(16)}`);

	if (sizeNum > 0x400000n) {
		log(`[Nebula] size 过大(>4MB)，跳过`);
	} else {
		for (let i = 0n; i < sizeNum; i += CHUNK_SIZE) {
			let chunkSize = i + CHUNK_SIZE <= sizeNum ? CHUNK_SIZE : sizeNum - i;
			let readRes = send_command(`m${(srcNum + i).toString(16)},${chunkSize.toString(16)}`);
			if (readRes && readRes.length > 0) {
				let wr = send_command(`M${(destNum + i).toString(16)},${chunkSize.toString(16)}:${readRes}`);
				if (wr !== "OK") {
					log(`[Nebula] !! 写失败 @offset 0x${i.toString(16)} resp=${wr}`);
					break;
				}
			} else {
				log(`[Nebula] !! 读源失败 @offset 0x${i.toString(16)}`);
				break;
			}
		}
		validPatches++;
		log(`[Nebula] ✓ 已写回一页 hook 字节，累计 ${validPatches} 次`);
	}

	// pc+4 跳过 brk #0x70（4 字节指令），让目标继续执行
	let pcPlus4 = numberToLittleEndianHexString(pcNum + 4n);
	send_command(`P20=${pcPlus4};thread:${tid};`);
}

log(`[Nebula] 脚本结束：成功代写 ${validPatches} 次,无效断点 ${invalidBreakpoints} 次`);
send_command(`D`);   // detach
