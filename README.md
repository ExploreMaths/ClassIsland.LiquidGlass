# ClassIsland.LiquidGlass

为 [ClassIsland](https://github.com/ClassIsland/ClassIsland) 主界面应用液态玻璃（Liquid Glass）材质：桌面背景原样透过玻璃层，
仅在边缘发生折射，并随行长度变化呈现类似水面的波动。

材质算法移植自 [kyant0/AndroidLiquidGlass](https://github.com/kyant0/AndroidLiquidGlass)（SDF 折射 + 色散 + 边光 + 投影），
按 ClassIsland 2.1.0.x / SkiaSharp 2.88 的能力实现：几何与着色器在独立的 WGL GPU 线程上烘焙，
回读成位图贴到 Avalonia 的软件渲染表面上；GPU 不可用时自动回落到 Skia 位移图（CPU）管线。

![截图](docs/screenshot.png)

![细节](docs/detail.png)

![文字颜色自适应](docs/adaptive-foreground.png)

> 同一玻璃层置于不同桌面背景：浅色背景下文字转为黑色，深色背景下转为白色。

![晃动](docs/wobble.gif)

> 行内新增组件时（布局宽度 647 → 723 DIP），玻璃以 `spring(0.6, 250)` 跟随新宽度：先滞后，随后轻微过冲并回正。
> 动图由同一渲染器与弹簧逐帧离屏输出，按 0.5× 速度播放。

## 特性

- **真透明**：玻璃内部逐像素等于背后的桌面（不模糊、不着色），仅在 12dp 边缘带发生折射
- **SDF 折射**：圆角矩形有向距离场配合 `circleMap(1 + sd/H)` 位移曲线，弯折强度与曲率一致；取样方向与上游一致（`-refractionAmount`，向内）
- **色散**：7 次采样（red / orange / yellow / green / cyan / blue / purple），带 `(cx·cy)/(halfW·halfH)` 象限项，四角最强、沿轴为零
- **边光**：三种样式，对应上游 `HighlightStyle`
  - **方向**（默认，上游 `Default`）：以 `pow(|dot(grad, normal)|, falloff)` 作描边画笔，45°、0.5dp、Plus 叠加
  - **环境光**（上游 `Ambient`）：逐行移植上游着色器，只在 `step(0, d)` 的半边生效，SrcOver 混合
  - **纯色**：不走着色器，整圈 0.38×强度 的描边
- **投影**：填充 → 反向偏移 Clear → 整层模糊（24dp，黑 10%）
- **晃动**：二阶弹簧 + 液面波，随行宽变化撑开、过冲、回弹
- **文字颜色自适应**：按玻璃背后的平均亮度在两档之间切换（黑 / 白），带迟滞防抖
- **五档预设**：Transparent / Surface / Adaptive / Adaptive Full / 自定义

## 预设

设置页顶部为「材质预设」下拉框。插件安装后立即生效，无全局开关，材质表现仅由该下拉框决定：

| 预设 | 材质 |
|---|---|
| **Transparent** | 全透明：模糊 0、饱和度 1.0、表面着色 0，桌面原样透过，仅在 12dp 边缘发生折射 |
| **Surface** | 磨砂：模糊 4dp、饱和度 1.5、表面着色 8%、内阴影 12% |
| **Adaptive** | 文本自适应：材质同 Transparent，仅文字颜色随玻璃背后的亮度切换 |
| **Adaptive Full** | 文本与材质全自适应：亮处提亮、变模糊，暗处压暗、变清晰（详见下文「材质与自适应」） |
| **自定义** | 使用下方自定义参数 |

设置页沿用 ClassIsland 自身的排版：`IconText` 分组标题 + FluentAvalonia `SettingsExpander` 卡片，
每项为「图标 · 标题 · 说明 · 右侧控件」。

![设置页](docs/settings.png)

选择「自定义」时展开完整参数：

![自定义材质](docs/settings-custom.png)

![预设对比](docs/presets.png)

> 上：Transparent（墙面光影细节原样透过）；下：Surface（同一区域被磨平并整体提亮）。

前四档预设下，自定义参数不参与计算，取值保留；切换回「自定义」后立即生效。

## 安装

1. 下载 Release 中的 `ClassIsland.LiquidGlass-2.0.0.cipx`（预发布资产带 `-pre.N` 后缀，如 `-2.0.0-pre.2.cipx`）
2. 解压到便携包 `data/Plugins/classisland.liquidglass/`，或在 ClassIsland 中通过「插件 → 从本地文件安装」
3. 插件加载后自动接管主界面背景，无需额外启用主题（1.3.27 起主题包机制已移除，旧的
   `data/Config/Themes/classisland.liquidglass/` 会在启动时自动清理）

便携包目录结构：

```
ClassIsland.exe
app-2.1.0.1-0/
data/
  Plugins/classisland.liquidglass/    ← 插件（dll + manifest.yml + icon.png + README.md + Licenses）
  Config/Plugins/classisland.liquidglass/GlassSettings.json   ← 配置（首次运行生成）
```

## 参数

配置文件：`data/Config/Plugins/classisland.liquidglass/GlassSettings.json`。

### 通用设置

| 参数 | 默认 | 说明 |
|---|---|---|
| `Preset` | `adaptive` | 材质预设：`transparent` / `surface` / `adaptive` / `adaptivefull` / `custom` |
| `BackdropMode` | `auto` | 背景来源：`auto`（Windows 实时抓屏，其余平台用壁纸）/ `wallpaper` / `file` / `live` / `none` |
| `BackdropImagePath` | 空 | `BackdropMode` 为 `file` 时使用的图片路径 |
| `CaptureFrameRate` | 60 | 玻璃刷新频率：巡检与实时背景抓取均依此执行；旧配置里的 30 会在启动时自动升为 60。`file` 模式固定每 5 秒兜底刷新 |
| `ExcludeWindowFromCapture` | true | 截取桌面时排除本窗口，避免将窗口自身纳入背景 |
| `ForceTransparentBackground` | true | 将主界面行背景置为透明 |
| `MaxRenderScale` | 1.5 | 玻璃层渲染倍率上限 |
| `WobbleStrength` | 1 | 晃动幅度 |
| `WobbleFrequency` | 2.5 | 弹簧刚度（Hz） |
| `WobbleDamping` | 0.6 | 阻尼比，取值 0.4~0.6 时保留一次可见余摆 |

### 材质参数

仅 `Preset` 为 `custom` 时参与计算；选择其他预设时数值会保留，但不影响渲染。

| 参数 | 默认 | 说明 |
|---|---|---|
| `RefractionHeight` | 12 | 折射带宽度（dp），应小于行的圆角半径 |
| `RefractionAmount` | 24 | 边缘横向折射位移（dp），原样代入，不做封顶 |
| `BlurRadius` | 0 | 背景模糊半径（dp），取值为 0 时完全透明 |
| `Saturation` | 1.0 | 背景饱和度 |
| `SurfaceOpacity` | 0 | 表面着色，在玻璃层内叠加白色 |
| `HighlightOpacity` | 1.0 | 边光强度，等同上游 `Highlight.alpha`，1 为上游默认值 |
| `HighlightStyle` | `default` | 边光样式：`default`（方向）/ `ambient`（环境光）/ `plain`（纯色） |
| `InnerShadowOpacity` | 0 | 玻璃内侧内阴影强度 |
| `ShadowRadius` | 24 | 外投影模糊半径（dp），取值为 0 时不绘制 |
| `DepthEffect` | false | 折射是否叠加向心分量 |
| `ChromaticAberration` | false | 是否启用色散 |
| `AdaptiveForeground` | true | 文字颜色是否随背景亮度切换 |

## 材质与自适应

### 亮度采样

将玻璃区域缩至 5×5，按 `0.2126R + 0.7152G + 0.0722B` 取 25 个像素的平均亮度。
亮度先以 0.3s 时间常数平滑（约 1 秒到位 95%，与上游 `tween(1000)` 接近），再只取两档：

- 暗 → 纯白文字，亮 → 纯黑文字，不经过中间灰阶
- 阈值带迟滞：已经是白字的要到亮度 ≥ 0.60 才转黑，已经是黑字的要到亮度 ≤ 0.42 才转白，
  背景亮度恰好卡在边界时不会来回闪

前台文本颜色与宿主前景色设置**同时**就是这一档的结果，档位切换当拍生效（实测 0~1ms），
不会出现「画面已经变了、文字还停在旧颜色」的滞后。

- 组件或行自行指定的前景色（如倒计时的强调色）不受影响
- 波纹提醒（上课 / 下课）播放期间不做任何改色，提醒结束后重新测量再交还自适应
- 插件卸载时将 `CustomForegroundColor`、`IsCustomForegroundColorEnabled` 还原为原值

### 全自适应的材质映射

**Adaptive** 仅调整文字颜色，材质仍为 Transparent。**Adaptive Full** 将材质一并交由亮度决定，
与上游 Adaptive luminance glass 一致：先将亮度映射为 `l = sign(x)·x²`（`x = 2·luminance − 1`），再取三组取值。

| 量 | 亮侧（l > 0） | 暗侧（l < 0） |
|---|---|---|
| brightness | 0.1 → 0.5 | 0.1 → −0.2 |
| contrast | 1 → 0 | 1 |
| blur | 8dp → 16dp | 8dp → 2dp |
| saturation | 1.5 | 1.5 |

![全自适应](docs/adaptive-full.png)

> 上：深色桌面，玻璃压暗、边缘变清晰、文字转为白色；下：浅色桌面，玻璃提亮、整体变模糊、文字转为黑色。

三项参数合成为单个 `colorControls` 颜色矩阵，公式与上游 `backdrop/effects/ColorFilter.kt` 对应；
平移量按 Skia 的 0~1 归一化分量取值，即 `t = 0.5 − 0.5·contrast + brightness`。
取值量化到 0.01 后才重新烘焙，静止时不产生额外开销。

## 性能

玻璃的每帧成本分三段：**抓屏 → 烘焙 → 合成**。实测链路（2560×1440 / 150% 缩放，
玻璃烘焙尺寸 1696×225，即封顶在窗口物理比例 1.5 倍）：

| 段 | 实测 |
|---|---|
| 抓屏（Magnification，发起到拿到像素） | p50 9ms（首帧 19ms） |
| 逐像素对比（整帧） | p50 1.9ms，p90 3.0ms（在抓屏线程上跑，不占界面线程） |
| GPU 烘焙（绘制 + 回读） | 回读 p50 5~9ms（1.3.29 前烘焙 2.4 倍时回读 35ms） |
| 抓屏开始 → 烘焙图可上屏 | p50 16ms |

背景持续变化时（60fps 换色测试画面）：抓屏 30~43 次/秒、烘焙 19~30 次/秒、ClassIsland 整机
CPU 占用 2.6%（24 核占比）；桌面静止时抓屏约 12~15 次/秒、烘焙 0 次/秒。

具体措施：

- **GPU 烘焙**：独立的 WGL 上下文 + `GRContext`，在专用线程上跑折射 / 模糊 / 边光；失败原样回落到 CPU 位移图
- **渲染目标与回读位图复用**：尺寸不变时复用同一张 3.9MB 纹理与回读缓冲，不再每帧分配/回收 ——
  回读中位数 10ms → 6ms，峰值 43ms → 17ms（抖动主要来自驱动反复分配 VRAM）
- **重绘对齐帧边界**：烘焙完成后的重绘排进下一帧的渲染回调，`InvalidateVisual` 必然赶在该帧合成前，
  不再有 50% 概率被甩到再下一帧
- **画面不变不重绘**：每帧抓取结果与上一帧**逐像素**比对（8 字节一组整块比，任一不等立即早退），
  无变化即丢弃，玻璃沿用上一张；尚未烘出任何图时不走这条捷径，启动首帧 1 秒内出图。
  1.3.28 及更早用的是按短边 48 格自适应的稀疏网格（步长 2~16px），只查约 6% 的像素，
  4×4 格子里的小变化会被判成「无变化」，玻璃因此慢半拍
- **烘焙分辨率封顶在窗口物理比例**：自动模式的上限取 `GetWindowRect ÷ TopLevel.Bounds` 实测值，
  不再用到 3.0 的硬上限。岛根自带 1.6 布局缩放再乘系统 1.5 会烘出 2714×361，而玻璃只显示
  1696×225 物理像素，多烘的 40% 全花在回读上（35ms → 9ms，端到端 63 → 16ms）
- **调度优先级 `Input`**：巡检定时器与换帧续抓链都挂在 `DispatcherPriority.Input` 上。
  挂在 `Render` 上会被宿主每帧重绘饿住，设定 17ms 实际 70~90ms 才跑一拍，抓屏只剩 11~17 次/秒
- **运动窗口 + 占空比闸门**：最近 400ms 换过帧就按 32ms（约 30 次/秒）抓，连续无变化才退到 66ms；
  同时保证抓屏间隔不小于实测单帧耗时的 2 倍（上限 120ms），避免请求排队堆积
- **绘制在后台线程**：折射、模糊与高光不在界面线程执行，完成后交回界面线程贴图
- **渲染倍率封顶**：`MaxRenderScale`（默认 1.5）限制玻璃层分辨率；在 4K 200% 缩放下设为 `1.0` 可再减少约一半开销
- **帧率可调**：巡检与抓取统一由 `CaptureFrameRate` 驱动（默认 60fps）；降低帧率是减少 CPU 占用最直接的方式

进一步降低开销的配置示例：

```json
{
  "CaptureFrameRate": 10,
  "MaxRenderScale": 1.0,
  "ChromaticAberration": false,
  "ShadowRadius": 8
}
```

### 延迟的构成

端到端（桌面那一刻的画面 → 眼睛在玻璃里看到）约 **2 帧**：

- 抓屏拿到的必然是「已经显示过的桌面」，本身晚 1 帧，这是 DWM 的物理下限
- 抓屏 5~6ms + 烘焙 5~6ms 是串行链路，无法互相隐藏
- 最后还要等一次合成才会贴到屏幕上

把抓屏、烘焙、合成对齐到同一拍可以把两段节拍等待省掉；
再往下压只能换 DXGI Desktop Duplication（拿最新呈现帧，1~2ms），属于抓屏层重写。

## 诊断日志

位置：`%LOCALAPPDATA%\ClassIsland\liquidglass-diag.log`（单文件 2MB 轮转，历史留一份 `.1`）。

格式统一为「`[时:分:秒.毫秒]` + 中文说明」，例如：

```
[21:38:17.618] GPU烘焙计时：绘制=0ms 回读=5ms 2714×361
[21:38:42.845] GPU烘焙统计（60次）：p50=6ms p90=9ms max=55ms
[22:10:42.399] 文本跟色（档位切换）灰度=0.000
[22:11:26.411] 端到端 抓屏开始→可上屏 15ms
[22:09:12.153] 抓屏成功 屏幕=(575,-109) 1411×314，画面变化量 6.3，抓屏耗时 5ms，渲染比例=2.400
[22:10:12.906] [LG-STAT] 抓屏=34.5/s 烘焙=19.0/s 几何变=0.0/s 空闲=否 抓屏成本=9ms tick=16ms 间隔=32ms 被拦=0.0/s tick数=45.5/s 失败=0.0/s
[22:10:12.906] [LG-PERF] 抓屏=9ms 对比=2ms 换帧
[22:10:55.317] [LG-PERF] 帧完全一致，对比=2ms 跳过换帧，退避 2
```

反馈问题时附上该文件即可。

## 构建

需要 ClassIsland 源码（含 `ClassIsland.PluginSdk`）。两个仓库应放在同一级目录，插件通过相对路径找到 SDK：

```
某个目录/
  ClassIsland/                     ← github.com/ClassIsland/ClassIsland
    ClassIsland.PluginSdk/
      ClassIsland.PluginSdk.csproj
  ClassIsland.LiquidGlass/         ← 本仓库
    src/
```

```bash
git clone https://github.com/ClassIsland/ClassIsland.git
git clone https://github.com/ExploreMaths/ClassIsland.LiquidGlass.git
cd ClassIsland.LiquidGlass/src
dotnet build -c Release
```

SDK 位于其他位置时，使用 `-p:ClassIslandSdkPath=<路径>` 指向 `ClassIsland.PluginSdk.csproj`；
路径不存在时，构建将直接给出该提示，而不再抛出大量找不到 `ClassIsland.Core` 的错误。

产物为 `bin/Release/net8.0/ClassIsland.LiquidGlass.dll`，与其同目录的 `manifest.yml`、`icon.png`、`Licenses/`
一并放入 `data/Plugins/classisland.liquidglass/`。

### 关于 `LEGACY_SKIA`

ClassIsland 2.1.0.x 使用 SkiaSharp 2.88，其 SkSL 运行时在 CPU 表面上不支持 `step()` / `shader.eval()`，
且 `RuntimeEffect` 参与 CPU 绘制会导致进程 SIGILL。因此 CPU 回退路径把上游着色器展开为 Skia 位移图，
交由 `SKImageFilter.CreateDisplacementMapEffect` 采样背景；GPU 烘焙路径使用完整的 SkSL 着色器实现。

> 实测注意：把边光改成在 GPU 侧直接跑 `RuntimeEffect`（Stroke + MaskFilter + 空 children）会导致
> 进程原生崩溃且无托管堆栈，边光目前在两条路径上都是 CPU 烘 mask 描边。

## 已知限制

- 仅处理统一圆角的圆角矩形（`radiusAt` 已按四角结构实现，ClassIsland 侧提供统一半径）
- 主界面为空行时不绘制玻璃
- 窗口贴屏幕边缘时，折射采样按 clamp 外延
- 内阴影强度仍为固定 0.15，偏移取外投影半径（上游 `InnerShadow(color, radius, offset)` 可配）
- `offset` uniform 未实现，用裁剪对齐代替
- 实时桌面模式下，若系统无法确认「排除本窗口」已生效（回读校验不符、远程会话、句柄尚不可用），本轮抓取暂停，玻璃保持上一帧画面，待条件恢复后自动继续

## 致谢

- [kyant0/AndroidLiquidGlass](https://github.com/kyant0/AndroidLiquidGlass) — 折射、色散、边光、投影的原始实现（Apache-2.0）
- [ClassIsland](https://github.com/ClassIsland/ClassIsland) — 插件与主题框架

## 许可

Apache License 2.0，见 [LICENSE](LICENSE)。
