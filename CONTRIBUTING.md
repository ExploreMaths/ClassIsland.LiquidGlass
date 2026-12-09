# 参与开发

改动玻璃外观之前先读这一页。本仓库的材质不是「看起来像玻璃」，而是**逐项对齐**上游
[Kyant0/AndroidLiquidGlass](https://github.com/Kyant0/AndroidLiquidGlass)：参数、合成顺序、
公式都要能在上游源码里找到出处。评审和自测都以这一页为准，改完对照 `docs/*.png` 目测验收。

## 基准

- 上游：`Kyant0/AndroidLiquidGlass`，提交 `e09a0cb02de6d566c9de0070fcd3329d759ea005`
- 权威文件：
  - `backdrop/.../effects/Lens.kt`（折射、色散）
  - `backdrop/.../effects/ColorFilter.kt`（brightness / contrast / saturation）
  - `backdrop/.../effects/Blur.kt`
  - `backdrop/.../highlight/Highlight.kt`、`HighlightStyle.kt`（Default / Ambient / Plain）
  - `backdrop/.../shadow/Shadow.kt`
  - `app/.../catalog/destinations/AdaptiveLuminanceGlassContent.kt`
  - `app/.../catalog/destinations/GlassPlaygroundContent.kt`（Magnifier 档）
- 本仓库对应实现：`src/Rendering/Dcomp/BackdropShaders.cs`、`src/Models/GlassPresets.cs`、
  `src/Controls/LiquidGlassSurface.cs`

上游改版时先更新这里的提交号，再逐行比对，不要凭印象调参数。

## 目标效果

### 1. 合成顺序

固定为下面这条链，换序即 bug：

```
桌面抓屏 → colorControls(brightness, contrast, saturation)
        → blur(radius)
        → lens(refractionHeight, refractionAmount, depthEffect, chromaticAberration)
        → Highlight（描边）
        → Shadow（外投影）
        → （可选）Surface 白色叠加层
```

### 2. 默认档 Adaptive（= README 里的样子）

产品默认档不是上游 `AdaptiveLuminanceGlassContent`，而是**桌面原样透过 + 文字颜色自适应**：

```
preset  = adaptive            // = transparent + adaptiveForeground
lens    = lens(12dp, 24dp, depthEffect = true, chromaticAberration = false)
blur    = 0
sat     = 1.0
surface = 0
highlight = Default（45° 顶亮描边，0.5dp，Plus）
shadow  = 24dp，下移 radius/6 = 4dp，黑 10%
```

验收判据：岛内像素 ≈ 桌面本身（明暗、冷暖、纹理都不能被改变），只在边缘 `12dp` 内发生位移。
色散默认关闭（上游只有 Magnifier 演示把 `chromaticAberration` 设为 true，其余都是 0），开关在「边缘彩色」。
`docs/screenshot.png`、`docs/detail.png`、`docs/presets.png` 上排、`docs/adaptive-foreground.png` 都是这一档。

### 3. Adaptive Full（= 上游 AdaptiveLuminance 原样）

上游 `AdaptiveLuminanceGlassContent` 的公式逐字符照搬：

```
x = 2·luminance − 1
l = sign(x)·x²
brightness = l > 0 ? lerp(0.1, 0.5, l) : lerp(0.1, −0.2, −l)
contrast   = l > 0 ? lerp(1.0, 0.0, l) : 1.0
saturation = 1.5
blur       = l > 0 ? lerp(8dp, 16dp, l) : lerp(8dp, 2dp, −l)
lens       = lens(24dp, min(w,h)/2dp, depthEffect = true, chromaticAberration = false)
highlight  = Plain（均匀白描边 α 0.38）
surface    = 0
```

`docs/adaptive-full.png` 是这一档：深色桌面压暗变锐、文字转白；浅色桌面提亮变糊、文字转黑。
注意它在很亮的桌面（亮度 > 0.9）上会把岛内压成接近纯白（contrast → 0.19、brightness → 0.42），
这是上游公式的直接结果，不是渲染错误——默认档不要用这一档。

### 4. 其他预设

| 预设 | 上游出处 | 取值 |
|---|---|---|
| Transparent | `GlassPlaygroundContent` Magnifier 档（色散是可选开关，上游 playground 默认 0） | lens(12dp, 24dp, depth=true)，blur 0、sat 1.0、surface 0 |
| Surface | `LiquidButton(surfaceColor = White 0.3)` | lens(12dp, 24dp)，blur 2dp、sat 1.5、surface 0.3、无 depth、无色散 |
| Adaptive | 产品默认，见第 2 节 | — |
| Adaptive Full | `AdaptiveLuminanceGlassContent`，见第 3 节 | — |

### 5. 逐条视觉判据

对照 `docs/screenshot.png`、`docs/detail.png`、`docs/presets.png`、`docs/adaptive-full.png`：

1. 默认档岛内**不得**出现白膜、提亮或降饱和；桌面是暖色，岛内必须是同一个暖色。
2. 折射只发生在边缘 `refractionHeight` 以内；中心区域逐像素等于背景。
3. 圆角处位移最强；色散带 `(cx·cy)/(hx·hy)` 象限项，四角最强、沿中轴为零。
4. 边光是一条细描边（默认 Default 45° 顶亮，α 0.5），不能糊成一圈粗白边。
5. 投影只向下 4dp、黑度 10%、边界柔和；不能出现上方投影或硬边。
6. 玻璃只影响背景，岛上的文字不参与折射、不模糊、不重影。
7. 岛外形（圆角、行间距）必须与宿主行完全重合，不能出现半像素错位或「双层边框」。
8. 玻璃内部没有条纹、重影、假反射色带（抓屏边距不足会出现，见 Issue #1 Bug 5）。

### 6. 怎么验证

- 本机：`dotnet build -c Release`，装进 ClassIsland，切预设逐条目测第 5 节。
- CI：`.github/workflows/e2e.yml` 手动触发：
  - `render=dcomp-exclude`、`exclude=on`、`hold=8`：产出真实上屏的 `liquidglass-dcomp-live.png`
  - `preset=adaptiveall`：不改配置，走默认档
  - `wallmode=photo`：用 README 那张窗影照片铺屏，直接与 `docs/*.png` 对照
  - `wallmode=glyph` / `diag`：等宽字 / 45° 斜线，逐像素量折射与色散
- 日志判据：`[DComp] 参数 r=… 折射高=… 折射量=… 模糊=… 饱和=… 亮度=… 对比=… 边光=… 色散=… 深度=…`
  就是当次生效的材质，必须和第 2/3 节能逐项对上；`[GEOM] 玻璃带=…` 给出玻璃尺寸与 α。

### 7. 允许的偏差

只允许下面这些，其他按 bug 处理：

- `refractionAmount` 取 `min(w,h)/2` 时按行高就近取整到 20~24dp（宿主行高与上游 demo 方框不同）。
- CPU / GPU 烘焙的数值误差：逐像素比对单通道 ≤ 2/255。
- 抓屏边距、交换链对齐等工程差异，不得改变最终上屏像素的材质外观。
