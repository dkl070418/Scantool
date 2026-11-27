# ScandTool v1.0.0（ScandAll PRO 版）原版归档

用途：万一新版（v1.0.3+ 的 TWAIN 直连引擎）在某台机器上不合适，可以直接回到这一版继续干活。

## 依赖

- **必须装 ScandAll PRO**（这一版的扫描引擎就是它）
- PaperStream IP (TWAIN) 驱动
- 参数写在 `C:\ProgramData\ScandAllPRO\public_profiles\ScanTool.ini/.dsi`（工具自己生成）

## 怎么用

1. 新建一个空目录，例如 `D:\ScandTool-v100\`；
2. 把 `ScandTool-v1.0.0.exe` 拷进去；
3. 在它旁边建 `template\`，把本目录 `template\base.ini`、`template\base.dsi` 拷进去；
4. 双击 exe（会自动在该目录下建 staging/config/logs/caps）。
   - 沿用现有配置：把 `H:\Software\Scand\config\config.ini` 拷到新目录的 `config\` 下；
   - 沿用能力快照：把 `caps\saved\*` 一起拷过去。

> v1.0.0 不认识 `Engine=` 这个键（v1.0.3 才有），多一行不影响。

## 已验证

2026-11-27 15:13 在本机跑 `--selftest scan`：
`profile materialized` → `Init OK` → `Load OK` → `SetJPEGQuality(6) OK` → 枚举到 `PaperStream IP fi-7460` → **RESULT: PASS**。

## 校验

`source-v1.0.0.zip` 是 git tag `v1.0.0` 的完整快照（源码 + 模板 + 文档），可随时解压重编。
`ScandTool-v1.0.0.cs` 是该 tag 的 `src/ScandTool.cs` 单文件源码。

SHA256（生成于 2026-11-27 15:17）：

```
36E928E1543258295680D14C9218F3CAD9EF87FCF67349D40DBA261AAE6BCFB9  ScandTool-v1.0.0.cs
EC564E23EE180057403B6D09CB14079EF1D6D08DB1C644BA69FE94EBE23765FC  ScandTool-v1.0.0.exe
D6AC681B86965BC6DCF8DA9DEE5C285469A60D6C245C16A220130D2037D67F92  source-v1.0.0.zip
482C2DED35654D30F8DDE8CDEAFE5E0B3D108EC2A6DE708F924DE18F2D0DBE80  template/base.dsi
D97CE09097CDB8B1A4DE840D48BCE959A02D1D364EF82ABDBECF04BC29150739  template/base.ini
```
