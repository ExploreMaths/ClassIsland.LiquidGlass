# ClassIsland.LiquidGlass

给 [ClassIsland](https://github.com/ClassIsland/ClassIsland) 主界面换上液态玻璃（Liquid Glass）材质：桌面背景原样透过玻璃，
只在边缘向内弯折折射，并随行的长度变化像水面一样晃动。

材质算法移植自 [kyant0/AndroidLiquidGlass](https://github.com/kyant0/AndroidLiquidGlass)（SDF 折射 + 色散 + 边光 + 投影），
按 ClassIsland 2.1.0.x / SkiaSharp 2.88 的能力实现为「CPU 位移图 + Skia 图像滤镜」管线。

![截图](docs/screenshot.png)

![细节](docs/detail.png)

![文字颜色自适应](docs/adaptive-foreground.png)

> 同一块玻璃置于不同桌面：浅色下文字转黑，深色下文字转白。

![晃动](docs/wobble.gif)

> 行内新增一个组件时（布局宽度 647 → 723 DIP），玻璃以 `spring(0.6, 250)` 跟随新宽度：先滞后、再轻微过冲回正。
> 动图为同一渲染器与弹簧的逐帧离屏输出，0.5× 播放。

## 特性

- **真透明**：玻璃内部逐像素等于背后的桌面（不模糊、不铺白），仅 12dp 边缘带发生折射
- **SDF 折射**：圆角矩形有向距离场配合 `circleMap(1 + sd/H)` 位移曲线，弯折强度与曲率一致
- **色散**：7 次采样（red / orange / yellow / green / cyan / blue / purple），带 `(cx·cy)/(halfW·halfH)` 象限项，四角最强、沿轴为零
- **边光**：以 `pow(|dot(grad, normal)|, falloff)` 作描边画笔，45°、0.5dp、Plus 叠加
- **投影**：填充 → 反向偏移 Clear → 整层模糊（24dp，黑 10%）
- **晃动**：二阶弹簧 + 液面波，随行宽变化撑开、过冲、回弹
- **文字颜色自适应**：按玻璃背后的平均亮度在黑 / 白之间平滑过渡
- **五档预设**：Transparent / Surface / Adaptive / Adaptive Full / 自定义

## 预设

设置页顶部为「材质预设」下拉框。插件安装后即生效，没有总开关，材质只由该下拉框决定：

| 预设 | 材质 |
|---|---|
| **Transparent** | 全透明：模糊 0、饱和度 1.0、表面着色 0，桌面原样透过，仅 12dp 边缘折射 |
| **Surface** | 磨砂：模糊 4dp、饱和度 1.5、表面着色 8%、内阴影 12% |
| **Adaptive** | 文本自适应：材质同 Transparent，仅文字颜色随玻璃背后的亮度切换 |
| **Adaptive Full** | 文本 + 材质全自适应：亮处提亮、变糊，暗处压暗、变清（详见下文「材质与自适应」） |
| **自定义** | 使用下方自行调整的参数 |

设置页沿用 ClassIsland 自身的排版：`IconText` 分组标题 + FluentAvalonia `SettingsExpander` 卡片，
每项为「图标 · 标题 · 说明 · 右侧控件」。

![设置页](docs/settings.png)

选择「自定义」时展开完整参数：

![自定义材质](docs/settings-custom.png)

![预设对比](docs/presets.png)

> 上：Transparent（墙面的光影细节原样透过）；下：Surface（同一位置被磨平并整体提亮）。

前四档预设下，自定义参数不参与计算，数值保留；切回「自定义」立即生效。

## 安装

1. 下载 Release 中的 `ClassIsland.LiquidGlass-1.3.2.cipx`
2. 解压到便携包 `data/Plugins/classisland.liquidglass/`，或在 ClassIsland 中通过「插件 → 从本地文件安装」
3. 在「主题」中启用 `液态玻璃`

便携包目录结构：

```
ClassIsland.exe
app-2.1.0.1-0/
data/
  Plugins/classisland.liquidglass/         ← 插件
  Config/Themes/classisland.liquidglass/   ← 主题（插件自动安装）
```

## 参数

配置文件：`data/Config/Plugins/classisland.liquidglass/GlassSettings.json`。

### 通用设置

| 参数 | 默认 | 说明 |
|---|---|---|
| `Preset` | `adaptive` | 材质预设：`transparent` / `surface` / `adaptive` / `adaptivefull` / `custom` |
| `BackdropMode` | `auto` | 背景来源：`auto`（Windows 实时抓屏，其余平台用壁纸）/ `wallpaper` / `file` / `live` / `none` |
| `BackdropImagePath` | 空 | `BackdropMode` 为 `file` 时使用的图片路径 |
| `CaptureFrameRate` | 30 | 实时背景的抓取帧率 |
| `ExcludeWindowFromCapture` | true | 抓屏时排除自身窗口，避免无限套娃 |
| `ForceTransparentBackground` | true | 将主界面行背景置为透明 |
| `AutoEnableTheme` | true | 启动时自动启用插件附带的主题 |
| `MaxRenderScale` | 1.5 | 玻璃层渲染倍率上限 |
| `WobbleStrength` | 1 | 晃动幅度 |
| `WobbleFrequency` | 2.5 | 弹簧刚度（Hz） |
| `WobbleDamping` | 0.6 | 阻尼比，0.4~0.6 保留一次可见余摆 |

### 材质参数

仅 `Preset` 为 `custom` 时参与计算；选择其他预设时数值会保留，但不影响渲染。

| 参数 | 默认 | 说明 |
|---|---|---|
| `RefractionHeight` | 12 | 折射带宽度（dp），需小于行圆角半径 |
| `RefractionAmount` | 24 | 边缘横向折射位移（dp） |
| `BlurRadius` | 0 | 背景模糊半径（dp），0 为全透明 |
| `Saturation` | 1.0 | 背景饱和度 |
| `SurfaceOpacity` | 0 | 表面着色，玻璃内一层白 |
| `HighlightOpacity` | 0.5 | 45° 边光强度 |
| `InnerShadowOpacity` | 0 | 内圈内阴影 |
| `ShadowRadius` | 24 | 外投影模糊半径（dp），0 为不绘制 |
| `DepthEffect` | false | 折射是否叠加向心分量 |
| `ChromaticAberration` | false | 是否启用色散 |
| `AdaptiveForeground` | true | 文字颜色随背景亮度切换 |

## 材质与自适应

### 亮度采样

将玻璃区域缩至 5×5，按 `0.2126R + 0.7152G + 0.0722B` 取 25 个像素的平均亮度。
文字颜色由该亮度决定：亮于 0.5 用黑字，暗于 0.5 用白字，中间以 smoothstep 与 0.3s 时间常数平滑过渡
（上游为 `tween(1000)` 硬切，这里做连续插值以消除阈值附近的抖动）。

- 仅在灰度变化超过 1/16 时写入宿主设置，一次切换最多十余次写入
- 插件卸载时把 `CustomForegroundColor`、`IsCustomForegroundColorEnabled` 还原为原值
- 组件或行自行指定的前景色（如倒计时的强调色）不受影响

### 全自适应的材质映射

**Adaptive** 只改文字颜色，材质仍为 Transparent。**Adaptive Full** 将材质一并交给亮度，
与上游 Adaptive luminance glass 一致：先把亮度映射为 `l = sign(x)·x²`（`x = 2·luminance − 1`），再取三组值。

| 量 | 亮侧（l > 0） | 暗侧（l < 0） |
|---|---|---|
| brightness | 0.1 → 0.5 | 0.1 → −0.2 |
| contrast | 1 → 0 | 1 |
| blur | 8dp → 16dp | 8dp → 2dp |
| saturation | 1.5 | 1.5 |

![全自适应](docs/adaptive-full.png)

> 上：深色桌面，玻璃压暗、边缘变清、文字转白；下：浅色桌面，玻璃提亮、整体变糊、文字转黑。

三项参数合成为单个 `colorControls` 颜色矩阵，公式与上游 `backdrop/effects/ColorFilter.kt` 对应；
平移量按 Skia 的 0~1 归一化分量取值，即 `t = 0.5 − 0.5·contrast + brightness`。
数值量化到 0.01 后才重新烘焙，静止时不产生额外开销。

## 性能

玻璃为纯 CPU 合成，开销主要取决于像素数。四个手段控制成本：

- **空闲不重画**：几何与背景不变时不重绘；时钟跳秒引起的重绘只贴已烘焙位图，不重跑折射与高光
- **背景按需抓取**：`BackdropMode` 为 `file` 时仅几何变化或每 5 秒兜底刷新时抓取；实时桌面才按 `CaptureFrameRate` 走
- **渲染倍率封顶**：`MaxRenderScale`（默认 1.5）限制玻璃层分辨率，超出部分先按 1.5 倍绘制再放大，文字由宿主绘制不受影响；4K 200% 缩放下设为 `1.0` 可再省约一半
- **巡检降频**：静止时定时器降至约 8Hz 仅做几何检测，动画期间恢复 60Hz

进一步降低开销的配置示例：

```json
{
  "CaptureFrameRate": 10,
  "MaxRenderScale": 1.0,
  "ChromaticAberration": false,
  "ShadowRadius": 8
}
```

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

SDK 位于其他位置时，用 `-p:ClassIslandSdkPath=<路径>` 指向 `ClassIsland.PluginSdk.csproj`；
路径不存在时构建会直接给出这条提示，不再抛出一连串找不到 `ClassIsland.Core` 的错误。

产物为 `bin/Release/net8.0/ClassIsland.LiquidGlass.dll`，与其同目录的 `manifest.yml`、`icon.png`、`Theme/`
一并放入 `data/Plugins/classisland.liquidglass/`。

### 关于 `LEGACY_SKIA`

ClassIsland 2.1.0.x 使用 SkiaSharp 2.88，其 SkSL 运行时不支持 `step()` / `shader.eval()`，
且 `RuntimeEffect` 参与绘制会导致进程 SIGILL。默认构建因此把上游着色器展开为 CPU 位移图，
交由 `SKImageFilter.CreateDisplacementMapEffect` 采样背景，不依赖 `RuntimeEffect`；
`LEGACY_SKIA` 之外的代码路径仅在支持完整 SkSL 的运行时下可用。

## 已知限制

- 仅处理统一圆角的圆角矩形（`radiusAt` 已按四角结构实现，ClassIsland 侧提供统一半径）
- 主界面为空行时不绘制玻璃
- 窗口贴屏幕边缘时，折射采样按 clamp 外延

## 致谢

- [kyant0/AndroidLiquidGlass](https://github.com/kyant0/AndroidLiquidGlass) — 折射、色散、边光、投影的原始实现（Apache-2.0）
- [ClassIsland](https://github.com/ClassIsland/ClassIsland) — 插件与主题框架

## 许可

Apache License 2.0，见 [LICENSE](LICENSE)。
