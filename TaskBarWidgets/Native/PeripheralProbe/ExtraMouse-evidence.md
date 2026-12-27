# ExtraMouse 电量协议静态依据

两项扩展均复用既有 Feature 查询，限定集合中仅有一个无编号的 64 字节 Feature 报告，无 Input 或 Output。以下帧包含 Windows 的前导 00，固定请求补零至 65 字节。依据为公开源码及其样本，未做本机硬件验证。

## Glorious Model O Wireless（258A:2022）

- deepfry666/jige-battery（MIT）的 `src/Jige.Core/Adapters/MouseReceiverCatalog.cs`、`MouseBatteryProtocol.cs` 和 `MouseReceiverAdapter.cs` 列出 FFFF:0000、XVI-NEW 请求、100 ms 等待及应答。MI 仅放行 `tests/Jige.Core.Tests/BrandExpansionTests.cs` 中合成样本的 01，其他接口未经证实。
- Wachitugo/cheddar（MIT）的 `docs/PROTOCOL.md` 和 `Tests/DriverTests.swift` 区分在线、唤醒中和休眠。复用 `feature83` 路由 2，发送 `00 00 00 02 02 00 83`。仅 `00 A1 00 02 02 00 83` 后读充电位 0/1 和百分比 0–100。A2 不采信，匹配同一头部的 A4 仅返回休眠并停止采样。

## AJAZZ 2.4G 8K 接收器（3151:402D）

- Cheddar 的 `docs/PROTOCOL.md` 记录了 AJ159 Pro 接收器的产品串、FFFF:0002 控制集合描述符及实测帧。`Sources/Cheddar/Drivers/RongyuanDriver.swift`、`Tests/DriverTests.swift` 与 `windows/Cheddar.Core/Drivers/AjazzDrivers.cs` 给出鼠标槽、离线缓存和 Windows 偏移。未据集合顺序猜测 MI。
- 该 PID 共用，仅匹配完整产品串 `AJAZZ 2.4G 8K`（忽略 ASCII 大小写），不推断下游型号。复用 `royuan_mouse` 的 `00 F7`，等待 40 ms。只读 `00 00 00 pp 01 00 01 02` 中的 1–100%，拒绝离线帧和未就绪的零值，不推断充电状态。无需 AJ159 Pro 旧分支的识别命令。

## 兼容边界

- 248A:5B2F 不扩展。vamyane/MousePower（MIT）的 `src/mousepower/core/scanner.py` 未提供范围内可复用的其他固定厂商协议，不采用动态探测。
- 24AE 的 1870、1871、1872、1874、1876 在原集合声明 Input BB 长度 7–32 字节（含 ID）时，旧路径拒绝准入且不生成 BA A5 AA，和是否已有被动读数无关。186C 保持原路径。
- `ExtraMouse.cpp` 的 `OfflineSelfTests` 包含合成准入、请求和应答断言，不访问设备。

## AJAZZ NearLink（7768，未接入）

依据 battery-hub/battery-hub 2.1.4（MIT）的 `src/main/hid/drivers/table.js`（1799–1824 行）、`CHANGELOG.md`（#345、#62）和 `src/main/hid/unconfirmed.js`。上游将以下三款归在同一驱动下，六个 ID 均标为待实机确认。本次仅静态核对，未接触设备。

| 型号 | 接收器 PID | 有线 PID | 证据范围 |
| --- | --- | --- | --- |
| AJ159 NL | 6426 | 6D26 | #345 有接收器推送样本 |
| AJ159 NL P | 6425 | 6D25 | 上游转述 alfaisaldev 的信息块读取结果 |
| AJ179 NL P | 642E | 6D2E | #62 按驱动配置归类，`test/check-1205.test.js` 只核对匹配和连接类型 |

以下偏移从 Report ID 开始计 0。上游筛选 Usage Page FFB2，测试集合为 FFB2:0001。未找到可独立核验的 MI 和完整报告描述符。

- **被动 Input**。上游称约 30 秒一次。`test/check-1203.test.js` 的 #345 样本为 `06 FA 03 00 00 03 32 00 00`，偏移 6 的 32 为十六进制，表示 50%，有效范围 1–100。偏移 7 的 01 仅在有线时被上游用作充电标志。模式通知 `06 FA 02 00 00 06` 不含此读数。样本未证明 Input 总长，推送也没有已知的下游型号或断开判据，无法排除离线缓存。
- **主动 Output → Input**。`src/main/hid/drivers/tabled.js` 和同目录 `exchange.js` 表明信息查询会写出 `06 05 01 00 00 00` 补零至 64 字节。上述 #345 测试的合成应答为 64 字节，开头 `06 05 24 00 00 01 00 26 6D`，偏移 7–8 是小端 6D26，偏移 13 为 77%。休眠样本的型号为 0000。仅检查 `06 05` 和型号非零无法排除错型号，应区分请求回显并核对具体型号。没有其他型号的同等应答样本，也未独立证实查询及接口，故不发送。

同仓 AJ200 / AJ200P 使用 `0B 13`，ATK NearLink 即使同为 FFB2:0001 也使用 Report 04/05。没有证据将它们或其他 7768 PID 并入本协议。

## 既有接收器和电压换算的行为校验

- Corsair Bragi 仅在已连接槽位中确定唯一的 1B1C:1B4C 后读取。无法确认的同厂槽位与多个相同目标不合并。有效的两次千分比读数必须一致，提交前再次校验目标和在位掩码。失联、超范围或槽位变化时不上报。
- Finalmouse 仅在原有对应通道直接百分比查询无结果时使用电压。保留历史锚点和整数插值，2500–4600 mV 的全部 2101 个输入做单调性检查。超出此范围不估算。两条路径均仅用合成数据回放。
