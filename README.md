# MomentumBlur

MomentumBlur 是一款 Windows 桌面工具，可将 Momentum Mod 的 `.mtv` 回放批量录制为带运动模糊的 **60 fps H.264 MP4**。勾选多个回放后，程序会依次加载本地地图、录制各段画面，并在任务完成时合并成片。视频不含音轨。

当前版本使用 TGA 录制。需要 OBS 双模式的用户可以查看[旧版分支](https://github.com/StarrySkyMouse1/MomentumBlur/tree/old-obs-tga-20261207)。

## 运行环境

- Windows x64，支持 Direct3D 11 的显卡，以及可用的 Media Foundation H.264 编码器。
- 已安装的 Momentum Mod、对应的本地地图和回放文件。
- 已挂载的 ImDisk 内存盘，用于临时存放 TGA 帧。录制前程序会检查实际存储设备和目录链接。
- 可写的程序目录和有足够剩余空间的成片输出目录。首次从源码运行见[构建与启动](#构建与启动)。

## 录制第一条回放

1. 打开「设置」，选择**游戏根目录**。该目录应同时包含 `bin\win64\momentum.exe` 和 `momentum` 文件夹。
2. 点击「打开 ImDisk」并挂载内存盘。将 **TGA 监视目录**设为内存盘上的专用目录，例如 `R:\Capture`，再点击「生成链接目录」。程序会把游戏下的 `momentum\mmod_tga` 链接到 `R:\Capture\mmod_tga`。
3. 将**成片输出目录**设在持久存储上。确认配置就绪后，进入「任务」→「回放记录」，点击「刷新」。
4. 搜索地图或玩家，勾选一条回放，点击「创建任务」。在「执行队列」点击「开始 / 继续」。
5. 等待录制和合并完成，在成片输出目录查看 MP4。批量录制时，可以用「当前节点后暂停」让正在录制的片段先完成。

> 录制前程序会清理捕获目录中的残留 TGA 文件。请勿把其他素材放入 `mmod_tga`，录制期间请保持内存盘挂载。

## 画面与录制参数

游戏将连续的 TGA 帧写入内存盘。程序按帧号读取，用 D3D11 混合每个输出帧对应的样本，再交给 Media Foundation 编码。设置会自动保存，新建任务时会保存一份参数快照。

| 设置 | 取值与作用 |
| --- | --- |
| 超采样倍率 | 1–64 倍，默认 60 倍。1 倍时每个源帧直接输出，倍率越高，需要生成和处理的源帧越多。 |
| SVR 曝光比例 | 0–1，默认 0.5。默认使用每个输出帧周期后半段的样本，设为 0 时只取末尾样本。 |
| TGA 生成速率上限 | 默认 90 fps，设为 0 沿用游戏当前速率。它控制实际写帧速度，成片始终为 60 fps。 |
| 监视盘剩余空间下限 | 0–50%。剩余空间过低时程序会停止录制并收尾。 |
| 码率 | 0 为自动，也可指定 1–120 Mbps。 |
| 录制时隐藏 HUD 和回放栏 | 默认的精简界面保留底部速度数字，启用此项可隐藏全部 HUD。 |

例如，60 倍超采样下，1 秒成片需要 3,600 张源帧。若实际每秒生成 90 张，单是生成这些帧就需要约 40 秒。估算整段录制时间时还要计入地图加载、前后余量和编码收尾。

## 常见问题

- **录制中断后看不到同地图玩家**。退出 Momentum Mod，再打开 MomentumBlur，在「设置 → 录制路径」点击「恢复游戏设置」。没有待恢复记录时，按钮会询问是否仅开启自动加入地图大厅。
- **恢复范围**。录制前会在游戏的 `momentum/cfg/config.cfg.momentumblur.json` 记录参数原值。队列收尾、工具启动或下次启动录制时，若游戏已退出，工具会检查并还原仍为录制值的配置项。写入前会保留 `config.cfg.momentumblur-*.bak` 备份。游戏运行期间不会改写配置文件。

- **列表为空**。检查游戏根目录下的 `momentum\momtv`，程序会递归扫描其中的 `.mtv` 文件。录制还需要 `momentum\maps` 中对应的 `.bsp` 地图。
- **提示未设置内存盘或链接**。确认 ImDisk 已挂载、盘符与监视目录一致，再点击「生成链接目录」。普通硬盘目录无法通过内存盘验证。
- **录制因空间不足而暂停**。增大内存盘容量，或在「执行队列」中降低所选任务的前台 TGA 生成速率上限，再点击「开始 / 继续」。已完成的片段会保留，中断片段不会自动并入成片。
- **修改画面参数后旧任务没有变化**。已有任务沿用创建时的画面与编码参数。要应用新的超采样、曝光或码率，请重新创建任务。

## 数据与日志

运行数据保存在可执行文件旁的 `data\` 目录。迁移程序前请先退出应用并备份该目录，另行备份自选输出目录中的成片。

| 相对路径 | 内容 |
| --- | --- |
| `data/settings.json` | 全局设置 |
| `data/render-tasks.db` | 任务队列与执行状态 |
| `data/task-work/` | 各任务的工作文件和每次录制的 `*.capture.log` 日志 |

## 构建与启动

安装 .NET 10 SDK、Visual Studio 2026 的「使用 C++ 的桌面开发」工作负载、Windows SDK 和支持该版 Visual Studio 的 CMake。在能调用 `cmake` 和 `dotnet` 的 PowerShell 中，从仓库根目录执行以下命令。

```powershell
cmake -S src\Mmod.Native -B src\Mmod.Native\build -G "Visual Studio 18 2026" -A x64
dotnet build src\Mmod.App\Mmod.App.csproj -c Release
dotnet run --project src\Mmod.App\Mmod.App.csproj -c Release --no-build
```

首次配置会生成原生项目，之后可打开 [MomentumBlur.slnx](MomentumBlur.slnx)，将 `Mmod.App` 设为启动项目。构建应用时会自动编译并复制 `mmod_native.dll`。若升级 Visual Studio 后 CMake 仍引用旧版 `cl.exe`，在第一条命令的 `cmake` 后加上 `--fresh` 重新配置。

### 验证录制状态机

```powershell
dotnet run --project src\Mmod.SmokeTest\Mmod.SmokeTest.csproj -c Release -- recording
```

输出 `RECORDING_OK` 表示模拟录制流程通过。验证实际画面时，还需用游戏录制回放，检查成片的首尾、运动连续性和片段衔接。

## 项目结构

| 目录 | 职责 |
| --- | --- |
| [Mmod.App](src/Mmod.App/) | WPF 任务页、设置页与交互逻辑 |
| [Mmod.Core](src/Mmod.Core/) | 回放解析、游戏控制、任务调度、TGA 消费与媒体验证 |
| [Mmod.Native](src/Mmod.Native/) | C++、Direct3D 11 帧混合与 H.264 编码 |
| [Mmod.SmokeTest](src/Mmod.SmokeTest/) | 冒烟检查与模拟录制验证 |
| [scripts](scripts/) | 录制诊断和 HUD 辅助脚本 |

进一步阅读可参考[设计概览](docs/design.md)、[TGA 速率与停止边界](docs/design/TGA_CAPTURE_BACKPRESSURE.md)和 [SourceDemoRender 的运动模糊采样实现](reference/SourceDemoRender/)。
