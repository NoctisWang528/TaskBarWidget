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
