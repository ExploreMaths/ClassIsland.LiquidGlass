# ClassIsland.LiquidGlass

为 [ClassIsland](https://github.com/ClassIsland/ClassIsland) 主界面应用液态玻璃（Liquid Glass）材质：桌面背景原样透过玻璃层，
仅在边缘发生向内弯折的折射，并随行长度变化呈现类似水面的波动。

材质算法移植自 [kyant0/AndroidLiquidGlass](https://github.com/kyant0/AndroidLiquidGlass)（SDF 折射 + 色散 + 边光 + 投影），
按 ClassIsland 2.1.0.x / SkiaSharp 2.88 的能力实现为「CPU 位移图 + Skia 图像滤镜」管线。

![截图](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/screenshot.png)

![细节](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/detail.png)

![文字颜色自适应](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/adaptive-foreground.png)

> 同一玻璃层置于不同桌面背景：浅色背景下文字转为黑色，深色背景下转为白色。

![晃动](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/wobble.gif)

> 行内新增组件时（布局宽度 647 → 723 DIP），玻璃以 `spring(0.6, 250)` 跟随新宽度：先滞后，随后轻微过冲并回正。
> 动图由同一渲染器与弹簧逐帧离屏输出，按 0.5× 速度播放。

## 特性

- **真透明**：玻璃内部逐像素等于背后的桌面（不模糊、不着色），仅在 12dp 边缘带发生折射
- **SDF 折射**：圆角矩形有向距离场配合 `circleMap(1 + sd/H)` 位移曲线，弯折强度与曲率一致
- **色散**：7 次采样（red / orange / yellow / green / cyan / blue / purple），带 `(cx·cy)/(halfW·halfH)` 象限项，四角最强、沿轴为零
- **边光**：以 `pow(|dot(grad, normal)|, falloff)` 作描边画笔，45°、0.5dp、Plus 叠加
- **投影**：填充 → 反向偏移 Clear → 整层模糊（24dp，黑 10%）
- **晃动**：二阶弹簧 + 液面波，随行宽变化撑开、过冲、回弹
- **文字颜色自适应**：按玻璃背后的平均亮度在黑 / 白之间平滑过渡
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

![设置页](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/settings.png)

选择「自定义」时展开完整参数：

![自定义材质](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/settings-custom.png)

![预设对比](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/presets.png)

> 上：Transparent（墙面光影细节原样透过）；下：Surface（同一区域被磨平并整体提亮）。

前四档预设下，自定义参数不参与计算，取值保留；切换回「自定义」后立即生效。

## 安装

1. 下载 Release 中最新版本的 `ClassIsland.LiquidGlass-x.y.z.cipx`
2. 解压到便携包 `data/Plugins/classisland.liquidglass/`，或在 ClassIsland 中通过「插件 → 从本地文件安装」

安装即生效：玻璃完全由插件自身绘制与设置承载，无需也不依赖主题包（旧版的主题包机制已于 1.3.27 移除，升级时会自动清理）。

便携包目录结构：

```
ClassIsland.exe
app-2.1.0.1-0/
data/
  Plugins/classisland.liquidglass/         ← 插件
```

## 参数

配置文件：`data/Config/Plugins/classisland.liquidglass/GlassSettings.json`。

### 通用设置

| 参数 | 默认 | 说明 |
|---|---|---|
| `Preset` | `adaptive` | 材质预设：`transparent` / `surface` / `adaptive` / `adaptivefull` / `custom` |
| `BackdropMode` | `auto` | 背景来源：`auto`（Windows 实时抓屏，其余平台用壁纸）/ `wallpaper` / `file` / `live` / `none` |
| `BackdropImagePath` | 空 | `BackdropMode` 为 `file` 时使用的图片路径 |
| `CaptureFrameRate` | 60 | 玻璃刷新频率：巡检与实时背景抓取均依此执行，实际帧率与该值一致；`file` 模式固定每 5 秒兜底刷新 |
| `ExcludeWindowFromCapture` | true | 系统截图/截图工具中排除本窗口；玻璃自身的实时抓屏恒排除岛，不受此开关影响 |
| `ForceTransparentBackground` | true | 将主界面行背景置为透明 |
| `EdgeReflection` | true | 边缘反射（Magnifier 式透镜边缘），仅 Transparent / Adaptive 预设生效 |
| `EdgeChromatic` | true | 边缘彩色（色散彩虹纹），仅在边缘反射开启时生效 |
| `MaxRenderScale` | 1.5 | 玻璃层渲染倍率上限 |
| `WobbleStrength` | 1 | 晃动幅度 |
| `WobbleFrequency` | 2.5 | 弹簧刚度（Hz） |
| `WobbleDamping` | 0.6 | 阻尼比，取值 0.4~0.6 时保留一次可见余摆 |

### 材质参数

仅 `Preset` 为 `custom` 时参与计算；选择其他预设时数值会保留，但不影响渲染。

| 参数 | 默认 | 说明 |
|---|---|---|
| `RefractionHeight` | 12 | 折射带宽度（dp），应小于行的圆角半径 |
| `RefractionAmount` | 24 | 边缘横向折射位移（dp） |
| `BlurRadius` | 0 | 背景模糊半径（dp），取值为 0 时完全透明 |
| `Saturation` | 1.0 | 背景饱和度 |
| `SurfaceOpacity` | 0 | 表面着色，在玻璃层内叠加白色 |
| `HighlightOpacity` | 0.5 | 45° 边光强度 |
| `InnerShadowOpacity` | 0 | 玻璃内侧内阴影强度 |
| `ShadowRadius` | 24 | 外投影模糊半径（dp），取值为 0 时不绘制 |
| `DepthEffect` | false | 折射是否叠加向心分量 |
| `ChromaticAberration` | false | 是否启用色散 |
| `AdaptiveForeground` | true | 文字颜色是否随背景亮度切换 |

## 材质与自适应

### 亮度采样

将玻璃区域缩至 5×5，按 `0.2126R + 0.7152G + 0.0722B` 取 25 个像素的平均亮度。
文字颜色由该亮度决定：亮度高于 0.5 时使用黑色文字，低于 0.5 时使用白色文字，
二者之间以 smoothstep 与 0.3s 时间常数平滑过渡
（上游采用 `tween(1000)` 直接切换，此处改为连续插值，以消除阈值附近的抖动）。

- 仅在灰度变化超过 1/16 时写入宿主设置，一次切换最多产生十余次写入
- 插件卸载时将 `CustomForegroundColor`、`IsCustomForegroundColorEnabled` 还原为原值
- 组件或行自行指定的前景色（如倒计时的强调色）不受影响

### 全自适应的材质映射

**Adaptive** 仅调整文字颜色，材质仍为 Transparent。**Adaptive Full** 将材质一并交由亮度决定，
与上游 Adaptive luminance glass 一致：先将亮度映射为 `l = sign(x)·x²`（`x = 2·luminance − 1`），再取三组取值。

| 量 | 亮侧（l > 0） | 暗侧（l < 0） |
|---|---|---|
| brightness | 0.1 → 0.5 | 0.1 → −0.2 |
| contrast | 1 → 0 | 1 |
| blur | 8dp → 16dp | 8dp → 2dp |
| saturation | 1.5 | 1.5 |

![全自适应](https://raw.githubusercontent.com/ExploreMaths/ClassIsland.LiquidGlass/main/docs/adaptive-full.png)

> 上：深色桌面，玻璃压暗、边缘变清晰、文字转为白色；下：浅色桌面，玻璃提亮、整体变模糊、文字转为黑色。

三项参数合成为单个 `colorControls` 颜色矩阵，公式与上游 `backdrop/effects/ColorFilter.kt` 对应；
平移量按 Skia 的 0~1 归一化分量取值，即 `t = 0.5 − 0.5·contrast + brightness`。
取值量化到 0.01 后才重新烘焙，静止时不产生额外开销。

## 性能

玻璃采用纯 CPU 合成，开销主要取决于像素数，可通过以下四项措施控制：

- **画面不变不重绘**：每帧抓取结果与上一帧比对，无变化即丢弃，玻璃沿用上一张；时钟跳秒引起的重绘仅贴已烘焙位图，不重新执行折射与高光计算。巡检频率不受影响，始终等于 `CaptureFrameRate`
- **绘制在后台线程**：折射、模糊与高光在线程池完成，同一时刻只运行一个任务，完成后交回界面线程贴图，不阻塞窗口交互与动画
- **背景按需抓取**：`BackdropMode` 为 `file` 时仅在几何变化或每 5 秒兜底刷新时抓取；实时桌面按 `CaptureFrameRate` 逐帧抓取
- **渲染倍率封顶**：`MaxRenderScale`（默认 1.5）限制玻璃层分辨率，超出部分先按 1.5 倍绘制再放大，文字由宿主绘制，不受影响；在 4K 200% 缩放下设为 `1.0` 可再减少约一半开销
- **帧率可调**：巡检与抓取统一由 `CaptureFrameRate` 驱动（默认 60fps），动画期间提升至 60fps；降低帧率是减少 CPU 占用最直接的方式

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

SDK 位于其他位置时，使用 `-p:ClassIslandSdkPath=<路径>` 指向 `ClassIsland.PluginSdk.csproj`；
路径不存在时，构建将直接给出该提示，而不再抛出大量找不到 `ClassIsland.Core` 的错误。

产物为 `bin/Release/net8.0/ClassIsland.LiquidGlass.dll`，与其同目录的 `manifest.yml`、`icon.png`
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
- 「截屏时排除本窗口」在远程桌面会话下可能不生效（WDA_EXCLUDEFROMCAPTURE 被系统忽略），玻璃抓屏的按窗口过滤不受此限制
- 反馈抓屏相关问题时，请附上 `%LOCALAPPDATA%\ClassIsland\liquidglass-diag.log`，其中记录了排除校验结果与抓取区域的变化量

## 致谢

- [kyant0/AndroidLiquidGlass](https://github.com/kyant0/AndroidLiquidGlass) — 折射、色散、边光、投影的原始实现（Apache-2.0）
- [ClassIsland](https://github.com/ClassIsland/ClassIsland) — 插件与主题框架

## 许可

Apache License 2.0，见 [LICENSE](LICENSE)。
