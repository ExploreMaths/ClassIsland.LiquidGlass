# ClassIsland.LiquidGlass

给 [ClassIsland](https://github.com/ClassIsland/ClassIsland) 主界面换上 **液态玻璃**（Liquid Glass）材质：
桌面背景原样透过玻璃，只有边缘向内弯折折射，并随行的长度变化像水面一样晃动。

材质算法移植自 [kyant0/AndroidLiquidGlass](https://github.com/kyant0/AndroidLiquidGlass)（SDF + 折射 + 色散 + 边光），
并按 ClassIsland 2.1.0.x / SkiaSharp 2.88 的能力重写为「位移图 + 图像滤镜」实现。

![截图](docs/screenshot.png)

![细节](docs/detail.png)

![文字颜色自适应](docs/adaptive-foreground.png)

> 同一块玻璃换到不同桌面上：上为浅色，文字自动转黑；下为深色，文字自动转白（见「自动文字颜色」）。

![晃动](docs/wobble.gif)

> 动图演示的是「在主界面这一行里新增一个组件」：布局宽度 647 → 723 DIP（行是居中的，左右各外扩 38），玻璃用 `spring(0.6, 250)` 去追这个新宽度——先慢半拍、再带一点过冲回正。
> 帧是用同一套渲染器与弹簧逐帧离屏渲染的（云主机的 X 合成器刷新只有 ~0.5Hz，录屏抓不到这么短的过冲），播放速度为 0.5×。复现：设置 `LG_OFFLINE_DIR`（另见 `LG_OFFLINE_W0/W1/STEP`）后启动，会把每一帧写成 PNG。

## 特性

- **真透明**：玻璃内部逐像素等于背后的桌面（不开模糊、不铺白），只有 12dp 的边缘带发生折射
- **SDF 折射**：圆角矩形有向距离场 + `circleMap(1 + sd/H)` 的位移曲线，边缘的弯折强度与曲率一致
- **色散**：7 次采样（red / orange / yellow / green / cyan / blue / purple），带 `(cx*cy)/(halfW*halfH)` 象限项，四角最强、沿轴为零
- **边光**：`pow(|dot(grad, normal)|, falloff)` 作为描边画笔，45°、0.5dp 宽、Plus 叠加
- **投影**：填充 → 反向偏移 Clear → 整层模糊（24dp，黑 10%）
- **晃动**：行宽变化时玻璃先被撑开、过冲、回弹，二阶弹簧 + 液面波
- **文字色自适应**：玻璃背后偏亮时用黑字、偏暗时用白字，约 1 秒渐变过渡（见下）
- **五档预设**：Transparent / Surface / Adaptive / Adaptive Full / 自定义，一个下拉框切换（见下）

## 预设

设置页最上面是「材质预设」下拉框。装上插件就一直在用（没有总开关），材质只由这个下拉框决定：

| 预设 | 材质 |
|---|---|
| **Transparent** | 全透明：模糊 0、饱和度 1.0、表面着色 0，桌面原样透过，只有 12dp 边缘折射 |
| **Surface** | 磨砂：模糊 4dp、饱和度 1.5、表面着色 8%、内阴影 12%，像磨砂玻璃压住桌面 |
| **Adaptive**（文本自适应） | 材质同 Transparent，只有文字颜色按玻璃背后的亮度在黑 / 白之间切换 |
| **Adaptive Full**（文本 + 背景全自适应） | 文字和材质一起变：越亮越白越糊（blur 8→16dp、提亮、压对比），越暗越暗越清（blur 8→2dp、压暗），对齐上游 Adaptive luminance glass |
| **自定义** | 用你自己调的那组参数（折射、模糊、饱和度、晃动、色散、渲染倍率……） |

设置页跟 ClassIsland 自己的设置页同一个排版：`IconText` 分组标题 + FluentAvalonia 的 `SettingsExpander` 卡片，
每一项都是「图标 · 标题 · 灰色说明 · 右侧控件」，没有另画一套表单。

![设置页](docs/settings.png)

选「自定义」才会展开下面这组参数：

![自定义材质](docs/settings-custom.png)

![预设对比](docs/presets.png)

上：Transparent（墙面的光影细节原样透过来）；下：Surface（同样位置被磨平、整体提亮）。

选前四档时，下面的自定义参数不参与计算，数值原样留着你自己的；切回「自定义」立刻恢复。

## 安装

1. 下载 Release 里的 `ClassIsland.LiquidGlass-1.3.2.cipx`
2. 解压到便携包的 `data/Plugins/classisland.liquidglass/`，或在 ClassIsland 里「插件 → 从本地文件安装」
3. 在「主题」中启用 `液态玻璃`

便携包目录结构：

```
ClassIsland.exe
app-2.1.0.1-0/
data/
  Plugins/classisland.liquidglass/   ← 插件放这里
  Config/Themes/classisland.liquidglass/  ← 主题（插件会自动安装）
```

## 参数

配置文件：`data/Config/Plugins/classisland.liquidglass/GlassSettings.json`

| 参数 | 默认 | 说明 |
|---|---|---|
| `Preset` | adaptive | 材质预设：`transparent` / `surface` / `adaptive` / `adaptivefull` / `custom` |
| `RefractionHeight` | 12 | 折射带宽度（dp），仅 `custom` 生效 |
| `RefractionAmount` | 24 | 折射位移量（dp） |
| `BlurRadius` | 0 | 背景模糊；上游 Transparent 为 2，这里默认关闭 |
| `Saturation` | 1.0 | 背景饱和度；上游 `vibrancy()` 为 1.5 |
| `HighlightOpacity` | 0.5 | 边光强度 |
| `InnerShadowOpacity` | 0 | 内阴影（上游默认不画） |
| `ShadowRadius` | 24 | 外投影模糊半径（dp） |
| `DepthEffect` | false | 折射是否叠加向心分量 |
| `ChromaticAberration` | false | 是否开色散 |
| `WobbleStrength` | 1 | 晃动幅度 |
| `WobbleFrequency` | 2.5 | 晃动刚度（Hz） |
| `WobbleDamping` | 0.6 | 阻尼比，0.4~0.6 会留一次可见余摆 |
| `MaxRenderScale` | 1.5 | 玻璃层渲染倍率上限（降 CPU 用） |
| `AdaptiveForeground` | true | 文字颜色随背景亮度自动切换，仅 `custom` 生效 |
| `Brightness` / `Contrast` | 0 / 1 | 材质提亮与压对比，内部由 `adaptivefull` 按亮度算出来，`custom` 下不开放 |

## 自动文字颜色

![对比](docs/adaptive-foreground.png)

对应上游 Experiments 里的 **Adaptive luminance glass**：把玻璃区域缩到 5×5，取 25 个像素按
`0.2126R + 0.7152G + 0.0722B` 求平均亮度，亮于 0.5 用黑字、暗于 0.5 用白字，中间灰阶平滑过渡
（时间常数 0.3s，约 1 秒到位；上游是 `tween(1000)` 硬切，这里用连续插值把阈值附近的抖动也吃掉）。

**Adaptive** 只动文字，玻璃材质不变——仍然是 Transparent 的 lens-only。

**Adaptive Full** 连材质一起交给亮度。上游那一页的做法是先把亮度映射成
`l = sign(x)·x²`（`x = 2·luminance − 1`），再算三组值：

| 量 | 亮侧（l > 0） | 暗侧（l < 0） |
|---|---|---|
| brightness | 0.1 → 0.5 | 0.1 → −0.2 |
| contrast | 1 → 0 | 1 |
| blur | 8dp → 16dp | 8dp → 2dp |
| saturation | 1.5 | 1.5 |

![全自适应](docs/adaptive-full.png)

上：深色桌面——玻璃压暗、边缘变清、文字转白；下：浅色桌面——玻璃提亮、整体变糊、文字转黑。

也就是浅色桌面上玻璃更白更糊、深色桌面上更暗更锐。这里把 contrast / brightness / saturation
合成一个 `colorControlsColorFilter` 矩阵，公式与上游 `backdrop/effects/ColorFilter.kt` 逐行对应；
唯一要换的是平移尺度：上游 Android `ColorMatrix` 的平移是 0~255，Skia 的颜色分量是 0~1，
所以 `t = 0.5 − 0.5·contrast + brightness` 不能乘 255，否则整条玻璃会被提亮成不透明白板。
值只在量化到 0.01 后才重新烘焙，静止时不额外吃 CPU。

实现上是通过宿主的 `CustomForegroundColor` + `IsCustomForegroundColorEnabled` 达成的：

- 只在灰度变化超过 1/16 时才写一次，切换过程最多十几写；
- 插件退出（主界面卸载）时会把这两项还原成你原来的值；
- 行自己设了自定义前景色的组件不受影响（比如倒计时里的强调色）。

## 构建

需要 ClassIsland 源码（含 `ClassIsland.PluginSdk`）：

```bash
git clone https://github.com/ClassIsland/ClassIsland.git
git clone https://github.com/ExploreMaths/ClassIsland.LiquidGlass.git
cd ClassIsland.LiquidGlass/src
dotnet build -c Release -p:ClassIslandSdkPath=../../ClassIsland/ClassIsland.PluginSdk/ClassIsland.PluginSdk.csproj
```

产物：`bin/Release/net8.0/ClassIsland.LiquidGlass.dll`，连同同目录的 `manifest.yml`、`icon.png`、`Theme/` 一起放进
`data/Plugins/classisland.liquidglass/`。

### 为什么有 `LEGACY_SKIA`

ClassIsland 2.1.0.x 用的是 **SkiaSharp 2.88**，它的 SkSL 运行时不支持 `step()` / `shader.eval()`，
且 `RuntimeEffect` 一旦真正参与绘制会让进程 SIGILL。因此这里把 kyant 的着色器逐行折成 CPU 位移图，
交给 `SKImageFilter.CreateDisplacementMapEffect` 采样背景，完全不碰 `RuntimeEffect`。

## 已知限制

- 只处理统一圆角的圆角矩形（`radiusAt` 已按四角结构实现，ClassIsland 提供的是统一半径）
- 主界面为空行时不画玻璃
- 窗口贴屏幕边缘时，折射采样会按 clamp 外延

## 致谢

- [kyant0/AndroidLiquidGlass](https://github.com/kyant0/AndroidLiquidGlass) — 折射、色散、边光、投影的原始实现（Apache-2.0）
- [ClassIsland](https://github.com/ClassIsland/ClassIsland) — 插件与主题框架

## 许可

Apache License 2.0，见 [LICENSE](LICENSE)。

## 性能

玻璃是纯 CPU 合成的（SkiaSharp 这版没有 `RuntimeEffect`），所以开销基本只看像素数。插件做了四件事把它压下来：

- **空闲不重画**：几何、背景没变化时完全不重绘；窗口因为时钟跳秒而重绘时，也只是贴一张已经烘焙好的位图，不再重跑折射和高光。
- **背景按需抓取**：`backdropMode` 为 `file` 时壁纸是静态的，只在几何变化或每 5 秒兜底刷新时抓一次；只有实时桌面才按 `captureFrameRate` 走。
- **渲染倍率封顶**：`maxRenderScale`（默认 `1.5`）限制玻璃层分辨率，屏幕缩放更高时先按 1.5 倍画好再放大。文字由宿主自己绘制，清晰度不受影响；4K 200% 缩放下设成 `1.0` 还能再省一半。
- **巡检降频**：静止时定时器从 60Hz 降到约 8Hz 只做几何检测，动画期间才回到 60Hz。

想进一步降：
```json
{
  "captureFrameRate": 10,
  "maxRenderScale": 1.0,
  "chromaticAberration": false,
  "shadowRadius": 8
}
```
