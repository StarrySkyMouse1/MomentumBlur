# Momentum TGA 运动模糊合成

双模式旧版开发规格见：`superpowers/specs/2026-07-17-mmod-record-next-design.md`
双模式旧版实施计划见：`superpowers/plans/2026-07-17-mmod-record-next-implementation.md`

## 一句话

应用通过 WPF 任务页编排 Momentum 回放录制，将连续 TGA 帧交给 Native D3D11 按 SVR 末段曝光混合并由 Media Foundation 编码 H.264，输出 60 fps 成片。支撑录制和收尾的契约见 [TGA 速率与停止边界](design/TGA_CAPTURE_BACKPRESSURE.md)。设置页提供录制路径、TGA 录制和基础输出参数。旧版实现位于 `old-obs-tga-20261207`。
