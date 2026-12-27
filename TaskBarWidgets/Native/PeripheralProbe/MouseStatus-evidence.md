# 鼠标电量报文

## ATK NK 电量查询

依据 MIT 许可的 evren-oct/vigil-watt `6be06a18510b8741f160e384764a107b79103273`。
`docs/hardware/brands/atk.md` §11 记录社区 #105 实测，集合和读写条件见
`src/VigilWatt.Core/Plugins/Atk/` 下的 `atk-catalog.json`、`AtkRoutes.cs`、
`AtkPlugin.QueryFf05` 和 `AtkFf05Codec.cs`。

| VID:PID | 端点 | 每轮一次的请求前缀 | 上游记录的应答前缀 |
| --- | --- | --- | --- |
| 373B:1223 | A9 2.0 NK 有线 MI_02&Col02 | 08 7D 72 00 00 00 07 01 | 08 72 00 3B 00 07 01 4D（77%） |
| 373B:1216 | NK NANO 接收器 MI_02&Col04 | 08 7D 72 02 00 01 07 01 | 08 72 00 05 00 07 01 35（53%） |

沿用 Nordic 的物理鼠标、FF05/0001 和双向报告 08 检查。请求补零至 64 字节，
只接受含报告号的 64 字节应答，匹配 `08 72 00 xx 00 07 01` 后取第 8 字节，
仅采信 2–100%。不查 010F，充电未知。接收器不证明配对型号，端点独立。

HID Host 的 ATK 鼠标走 FF02，ExtraMouse 的 atk_nk 走 FF02/FF04。
未扩展 COMPX 或 M HUB，避免与既有探测重叠。新增夹具仅用合成数据，本项目未实机验证。

## 仅接收输入报告的通道

- Xenta R1 的 1D57:FA61 接收器只读 000A:0000 的 03 输入报告。只接受型号 10、状态 01 或 03 及 1–10 的档位，按 10% 估算。首次接通偶有 100% 占位，等待第二个有效报告。不得将相同报头的 FA60/FA65 百分比改为十档。依据为 MIT [Battery Hub 的 Beken 协议](https://github.com/battery-hub/battery-hub/blob/b4062f7d57128b92d819fd7f989e29a7dbc31002/src/main/hid/drivers/beken.js)及[型号和帧样例](https://github.com/battery-hub/battery-hub/blob/b4062f7d57128b92d819fd7f989e29a7dbc31002/test/scan-1130.test.js)。
- 狼蛛 AULA 8K 只认 320F:22A0、MI01、FF1C:0092 和完整产品串。64 字节状态必须以 04 00 00 1A 00 00 00 00 开始，取偏移 8 的 1–100，偏移 9 仅做有效性检查。依据为 MIT [VigilWatt 狼蛛目录](https://github.com/evren-oct/vigil-watt/blob/6be06a18510b8741f160e384764a107b79103273/src/VigilWatt.Core/Plugins/Aula/aula-catalog.json)。

两者均不发送设置、初始化或查询包，未收到匹配报告时没有新读数。
