> **结论（2026-11-27 14:49）**：TWAIN 直连可行 —— 用 NTwain 3.1.0 实测能打开 PaperStream IP fi-7460、
> 读到 273 项能力、并且支持 CAP_CUSTOMDSDATA。手搓 interop 的那版（TwainProbe.cs）在 OPENDSM 崩，已被 NTwain 版取代。
> 真扫一页（NtProbe.exe --scan <目录>）需要纸道里有纸。

# twain-probe — 不装 ScandAll PRO 的可行性探针（P1）

目标：证明「机器上只装 PaperStream IP (TWAIN) 驱动、不装 ScandAll PRO」时，ScandTool 能不能照常扫描。
做法：自己当 TWAIN 客户端（32 位），直接开 `C:\Windows\twain_32\Fjicube\Fjic4800.ds`，把 `template\base.dsi`
那份 XML 用 `DAT_CUSTOMDSDATA` 喂给驱动（ScandAll 内部就是这一步），再 native 传输拿 HBITMAP 自己存 JPEG。

## 编译 / 运行

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\twain-probe\build.ps1

tools\twain-probe\TwainProbe.exe --list     # 列数据源 + 打开 + 枚举能力 + 下发 base.dsi + 读回 DPI
tools\twain-probe\TwainProbe.exe --scan <输出目录> --pages 1   # 真扫一页
tools\twain-probe\TwainProbe.exe --all   <输出目录>
```

## 当前进度（2026-11-27 14:33）

| 步骤 | 状态 |
|---|---|
| 编译（csc /platform:x86, Pack=2 结构体） | ✅ 通过 |
| 显式 LoadLibrary + GetProcAddress 找 DSM_Entry | ✅ 通过（`C:\Windows\twain_32.dll`，版本 **1.7.1.3**） |
| `DAT_ENTRYPOINT` 登记 | ⛔ rc=1（正常：1.7 DSM 没有这个 2.x 接口） |
| `MSG_OPENDSM` | ⛔ **进程 ACCESS_VIOLATION（0xC0000005）** ← 卡在这里 |
| 试过 `C:\Windows\SysWOW64\TWAINDSM.dll`（TWAIN **2.5.1.0**，比 1.7 现代） | ⛔ 同样：DAT_ENTRYPOINT rc=1、OPENDSM 崩 |
| 已验证 app 身份结构内存正确 | ✅ Id=0 / Proto=2.4 / Groups=0x3 / ProductName@122 正确 |
| 试过 stdcall 与 cdecl 两种调用约定、protocol 1.0 与 2.4 | ⛔ 行为一致 |
| 列数据源 / 能力枚举 / CUSTOMDSDATA / 扫描 | 未执行（被上一步挡住） |

## 已经确认的事实（这些不受上面那个崩溃影响）

1. 驱动侧资产和 ScandAll 无关：`twain_32\Fjicube\Fjic4800.ds`、`FJTWSVIC` 服务、FTS 槽、`FJIC4800.xml` 都在。
2. `base.dsi` 的 XML **就是驱动 `CUSTOMDSDATA` 的原生载荷**（ScandAll 扫描时把它原样拷到 `%TEMP%\FiScn_iCubeDsData.dsi`）。
   所以改成 TWAIN 直连时，`SetCap/SetCapArray/SetCapFix32` 那套拼 XML 的代码可以原样复用。
3. 本机 TWAIN DSM 是 **1.7.1.3**（不是 2.x），`DAT_ENTRYPOINT` 用不上。

## 已排除的可能（2026-11-27 14:40 更新）

- 结构体对齐：按 `twain.h` 的 `#pragma pack(2)`，`TW_IDENTITY`=156 字节，内存实测 `Id=0 / Proto=2.4 / Groups=0x3 / ProductName@122` 全部正确。
- 调用约定：stdcall 与 cdecl 行为一致。
- 协议版本：1.0 与 2.4 都失败（1.7 DSM 上 1.0 直接崩，2.5 DSM 上 2.4 返回 rc=1 后崩）。
- `DAT_ENTRYPOINT/MSG_SET`：已按 2.x 规范填好 `Size=28 + DSMEntry + 四个内存回调`，仍 rc=1。
- 其它厂商数据源干扰：临时把 `twain_32\rowe`、`Uniscan FM1000` 改名排除后重试，**结果完全相同**（已恢复原名）。
- DSM 版本：`C:\Windows\twain_32.dll`=1.7.1.3、`TWAINDSM.dll`=2.5.1.0，两者都失败。

## 下一步要查的（按可能性排序）

1. **1.7 DSM 的 OPENDSM 崩溃点**：大概率是本机这份 `twain_32.dll`（1.7.1.3，可能是某个扫描仪驱动带的旧版）
   与现代调用约定/结构体细节不兼容。可试：
   - 找到机器上是否还有别的 DSM（`SysWOW64\twain_32.dll`、厂商目录里的 `TWAINDSM.dll`）并换用；
   - 把 `TW_IDENTITY` 换成 `Pack=1` 试一次（1.7 时代的头文件可能是 pack(1)）；
   - 用 `DAT_IDENTITY/MSG_GETDEFAULT` 之前先 `MSG_OPENDSM` 的空句柄变体试探（hwnd=0）。
2. 若 DSM 这条路继续崩，退路是：**用 WIA**（本机 fi-7460 没装 WIA 驱动，需另装）或
   **保留扫描引擎依赖 ScandAll 的 API**（那就必须装 ScandAll）。
3. 也可以引入成熟的 TWAIN 封装（Ntwain / TwainDotNet）作为对照实验，确认是"我的调用错"还是"这份 DSM 坏"。
4. **怀疑点**：本机 `C:\Windows\twain_32\` 下装了多个厂商的 DS（`Fjicube`、`rowe`、`Uniscan FM1000`、`wiatwain.ds`），
   DSM 在 OPENDSM 阶段枚举/加载它们时可能踩到坏 DS（`rowe\ROWE_ScanSeries.ds` 有 700 KB）。
   下一步可以临时把非 Fjicube 的 DS 目录改名排除，再试一次 —— 这一条最省事，先试它。

> 崩溃时的现象：控制台最后打印 `DAT_ENTRYPOINT MSG_SET rc=1`，随后 `exit=-1073741819`（0xC0000005）。
