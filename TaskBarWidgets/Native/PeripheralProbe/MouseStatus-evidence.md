# ATK NK 电量查询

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
