# ClassIsland 液态玻璃主题

把 ClassIsland 的主界面背景换成一块**真正会折射**的液态玻璃：桌面原样从玻璃里透出来（不模糊、不铺白），只有边缘向内弯折并分出彩色（色散），2px 的白色边光沿形状法线流动——也就是上游的 **Transparent Liquid Button**。
主界面的宽度或高度发生变化时，玻璃不会生硬地跟着变——它会先被撑开、再回弹、荡两下，像水面。

材质完全用 [kyant0/AndroidLiquidGlass](https://github.com/Kyant0/AndroidLiquidGlass)（`backdrop` 模块）的逻辑：圆角矩形 SDF、
7 次采样色散折射、`vibrancy + blur + lens` 的顺序、0.5dp 高光笔刷。区别只是把 AGSL 换成 SkSL，
并额外补上了「长度变化 → 晃动」这一层（上游只有交互反馈用的 spring，没有这个动画）。

![主界面预览](Docs/preview-desktop.png)

放在高饱和背景上（上游那个演示 App 的壁纸），透明材质才看得清：画面从玻璃里原样透出来，只有边缘被 lens 弯折。

![彩色背景](Docs/preview-desktop-color.png)

晃动（主界面多出一行时）：

![晃动](Docs/preview-wobble.gif)

圆角处的折射与色散特写：

![折射特写](Docs/preview-lens.png)

透明 vs 磨砂（同一份 SkSL，只改材质参数）：

![对比](Docs/preview-compare.png)

---

## 它由两部分组成

| 组成 | 作用 |
| --- | --- |
| `ClassIsland.LiquidGlass` 插件 | 抓取窗口背后的桌面像素，用 Skia `RuntimeEffect` 画玻璃，并把主界面每行的底色设成透明 |
| `Theme/classisland.liquidglass` 主题包 | 让主界面自带的底色 / 描边 / 投影让位给插件（XAML 里画不出折射，所以只是个「让路」主题） |

插件启动后会自动把主题包复制到 `配置目录/Themes/` 并加入启用列表，所以**装插件即可，不需要再手动装主题**。

## 安装

1. 把 `ClassIsland.LiquidGlass.cipx` 丢进 ClassIsland 的插件安装入口（或在「设置 → 插件」里导入）。
2. 重启 ClassIsland。
3. 打开「设置 → 液态玻璃」调整参数；关掉「启用液态玻璃」可即时恢复原样。

要求：ClassIsland 2.1.x（.NET 10 / Avalonia 12 / SkiaSharp 3.119）。实时桌面截取只支持 Windows 10 2004 及以上。

## 设置项

| 项 | 默认 | 说明 |
| --- | --- | --- |
| 背景来源 | 自动 | `实时桌面` 截取窗口背后画面；`壁纸` 直接读桌面壁纸；`纯色` 用程序化色场兜底 |
| 折射高度 | 12 dp | 边缘被弯折的宽度，建议小于圆角半径 |
| 折射位移 | 24 dp | 边缘采样向内偏移的距离，越大越像「厚玻璃」 |
| 模糊半径 | **0** | 0 = 完全透明；调到 10~16 就是上游的 Surface 磨砂质感 |
| 饱和度 | **1.0** | 1.0 = 不动；1.5 是上游 `vibrancy()` 的磨砂取值 |
| 表面着色 | **0%** | 0 = 不铺白；6% 是 Surface 的白雾 |
| 边光 / 内阴影 / 投影 | 55% / 0% / 18dp | 上游 `Highlight` / `InnerShadow` / `Shadow` 的默认量级 |
| 晃动强度 | 1.0 | 0 关闭晃动；1 为原样；可加到 3 |
| 晃动频率 | 1.8 Hz | 二阶跟随系统的固有频率 |
| 晃动阻尼 | 0.5 | 越小余摆越多 |
| 帧率 | 30 fps | 桌面截取刷新率，掉帧时先降这个 |

## 实现要点

### 1. 折射与色散（移植自上游）

`Shaders/refraction.sksl` 与上游 `Shaders.kt` 逐字对应：

```
sd = sdRoundedRect(centeredCoord, halfSize, radiusAt(centeredCoord, cornerRadii))
if (-sd >= refractionHeight) return content.eval(coord);   // 内部不折射
d = circleMap(1 - -sd / refractionHeight) * refractionAmount
grad = normalize(gradSdRoundedRect(...) + depthEffect * normalize(centeredCoord))
dispersionIntensity = chromaticAberration * (x * y) / (halfSize.x * halfSize.y)
```

然后按 `<red> <orange> <yellow> <green> <cyan> <blue> <purple>` 七个采样点累加，
各通道权重 `r/3.5`、`g/3.5`、`b/3.0`、`a/7.0` 与上游完全一致——色散不是近似的「加法边缘」，而是真的一次七次采样。

和上游的两点差异：

* 上游的 `offset` uniform（用于把画布原点挪到形状原点）在这里由 `canvas.Translate(rect.X, rect.Y)` 代替，着色器里的坐标天然以面板左上角为 0。
* 多了 `ripple*` / `glint*` 均匀变量，给晃动用，静止时它们为 0，等于没有。

### 2. 边光

`Shaders/highlight.sksl` 用同一个 SDF 的法线与光方向加权：

```
intensity = pow(abs(dot(grad, normal)), falloff)
```

画成 2px 描边 + 0.25dp 模糊 + `Plus` 混合，并在形状内裁剪——也就是上游 `HighlightModifier` 的做法。

### 3. 绘制顺序

严格按上游文档（`color filter ⇒ blur ⇒ lens`），Transparent 时前两步为空：

```
投影(drop shadow) → 折射(色散) → 表面着色(白 6%) → 边光(Plus) → 内阴影
```

默认走的是上游的 **Transparent** 分支：完全没有 colorFilter、没有 blur、没有 surface，
着色器的 `content` 直接就是屏幕像素，所以玻璃里看到的桌面是原样的，只有折射区被弯折。
`vibrancy`（1.5 倍饱和度，亮度权重 0.213 / 0.715 / 0.072，与上游 `ColorFilter.kt` 相同）与
`SKImageFilter.CreateBlur` 只在把模糊/饱和度调离默认值时才执行，并且整张背景只算一次，多块玻璃共用。

### 4. 晃动（本项目新增）

AndroidLiquidGlass 没有「尺寸变化」的动画，所以这里补了一个二阶跟随系统（`Animation/LiquidWobble.cs`）：

* 玻璃的尺寸不去直接等于布局尺寸，而是作为弹簧去追它：`ω = 2π·f`，`k = ω²`，`c = 2ζω`，半隐式欧拉积分。
* 变长时先把玻璃**撑过头**（`+Δ · 0.6`）再弹回；变短时先保持原尺寸再慢慢排空，两种情况都不会让文字溢出玻璃边缘。
* 变化量同时激发一圈沿边缘传播的液面波：`rippleAmp · exp(sd/decay) · sin(dot(coord, dir) · freq − phase)`，
  直接加在折射位移上，于是玻璃边缘真的会像水面一样抖一下，且振幅随时间指数衰减。
* 另有一道沿法线扫过的高光（`glintPhase`），随变化量淡入淡出。

`拉伸比例` 在绘制时按「当前面板尺寸」换算成每块玻璃的缩放，因此岛屿分离模式（每行一个胶囊）里每一行都会一起晃。

### 5. 接进 ClassIsland

* `LiquidGlassController` 在 `AppBase.Current.AppStarted` 后等主窗口出现，把 `LiquidGlassSurface` 插到主界面 `GridRoot` 的第 0 层（内容之下）。
* 每帧用 `RootMainWindowLinesItemsControl.GetRealizedContainers()` + `TransformToVisual` 求每行位置；
  `Settings.IsIslandSeperated` 为真时逐行画，否则合并成一整块。
* 桌面像素用 `BitBlt` 从屏幕 DC 抓，同时 `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` 把主窗口自己排除掉，
  否则会截到自己形成无限递归。
* 主界面行底色通过写本地值（优先级高于任何主题样式）变透明，主题开关变化时自动还原。

## 从源码构建

```bash
dotnet build -c Release          # 需要 .NET 10 SDK
```

产物在 `bin/Release/net10.0/`：把该目录打成 zip 并改名 `ClassIsland.LiquidGlass.cipx` 即可分发
（zip 根目录要有 `manifest.yml`）。

离线校验着色器（不需要 Windows）：

```bash
python3 tools/render_preview.py all
```

用 `skia-python` 加载**同一份** `Shaders/*.sksl` 渲染预览图，可以逐像素检查折射 / 色散 / 边光是否正确。

## 已知限制

* 实时桌面截取只在 Windows 生效；其他平台自动降级到「壁纸」或「程序化色场」，玻璃仍然会画，只是背景不是活的。
* `WDA_EXCLUDEFROMCAPTURE` 在部分屏幕录制软件 / 远程桌面下会被忽略，此时玻璃里会映出窗口自己（递归画面），把「背景来源」改成「壁纸」即可。
* 每帧从屏幕 DC 抓一次像素，4K 屏 + 大面积玻璃时建议把帧率降到 20 fps。

## 致谢与许可

* 折射、色散、边光的实现来自 [kyant0/AndroidLiquidGlass](https://github.com/Kyant0/AndroidLiquidGlass)（Apache-2.0），
  本项目的 SkSL 版本是其 AGSL 着色器的等价移植，许可证见 `Licenses/AndroidLiquidGlass-APACHE-2.0.txt`。
* 图标与预览图中的壁纸来自 [picsum.photos](https://picsum.photos)（Unsplash 授权）。
