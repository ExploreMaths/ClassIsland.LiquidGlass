# 参与开发

改动玻璃外观之前，先读这一页。本仓库的材质不是「看起来像玻璃」，而是**逐项对齐**上游
[Kyant0/AndroidLiquidGlass](https://github.com/Kyant0/AndroidLiquidGlass) 的合成结果：
外观参数、合成顺序、每一条公式都要能在上游源码里找到出处。评审与自测都以下面这份基准为准。

## 基准版本

- 上游仓库：`Kyant0/AndroidLiquidGlass`
- 基准提交：`e09a0cb02de6d566c9de0070fcd3329d759ea005`
- 权威文件：
  - `backdrop/src/commonMain/kotlin/com/kyant/backdrop/effects/Lens.kt`
  - `backdrop/src/commonMain/kotlin/com/kyant/backdrop/effects/ColorFilter.kt`
  - `backdrop/src/commonMain/kotlin/com/kyant/backdrop/effects/Blur.kt`
  - `backdrop/src/commonMain/kotlin/com/kyant/backdrop/highlight/Highlight.kt`、`HighlightStyle.kt`
  - `backdrop/src/commonMain/kotlin/com/kyant/backdrop/shadow/Shadow.kt`
  - `app/src/commonMain/kotlin/com/kyant/backdrop/catalog/destinations/AdaptiveLuminanceGlassContent.kt`

上游改版时先更新这一节的提交号，再逐行比对，不要凭印象改参数。

## 目标效果（验收基准）

### 1. 合成顺序

固定为下面这条链，任何一步换序都算 bug：

```
桌面抓屏 → colorControls(brightness, contrast, saturation)
        → blur(radius)
        → lens(refractionHeight, refractionAmount, depthEffect, chromaticAberration)
        → Highlight（描边）
        → Shadow（外投影）
        → （可选）Surface 白色叠加
```

### 2. Adaptive（默认预设）的取值

上游 `AdaptiveLuminanceGlassContent` 是唯一权威来源，公式逐字符照搬：

```
x  = 2·luminance − 1
l  = sign(x)·x²
brightness = l > 0 ? lerp(0.1,  0.5, l) : lerp(0.1, −0.2, −l)
contrast   = l > 0 ? lerp(1.0,  0.0, l) : 1.0
saturation = 1.5
blur       = l > 0 ? lerp(8dp, 16dp, l) : lerp(8dp, 2dp, −l)
lens       = lens(24dp, min(w,h)/2dp, depthEffect = true, chromaticAberration = false)
highlight  = Highlight.Plain        // 均匀白描边，α 0.38，宽度 0.5dp，模糊 0.25dp，Plus 混合
shadow     = Shadow.Default        // radius 24dp，下移 radius/6 = 4dp，黑 10%
surface    = 0                     // 上游这一页没有白色表面层
```

要点：**blur 是必带项**。上游没有「无模糊的纯透镜」这一档，`blur=0` 的玻璃只存在于
`Transparent` / Magnifier 系演示里，不能拿来做默认预设。

### 3. 其他预设

| 预设 | 上游出处 | 取值 |
|---|---|---|
| Transparent | `GlassPlaygroundContent` 的 Magnifier 档 | lens(12dp, 24dp, depth=true, chromatic=true)，blur 0、sat 1.0、surface 0 |
| Surface | `LiquidButton(surfaceColor = White 0.3)` | lens(12dp, 24dp)，blur 2dp、sat 1.5、surface 0.3、无 depth、无色散 |
| Adaptive | `AdaptiveLuminanceGlassContent` | 见上一节 |
| Adaptive Full | 同 Adaptive（材质与文字都随亮度） | 见上一节 |

### 4. 逐条视觉判据

对照 `docs/screenshot.png`、`docs/detail.png`、`docs/presets.png`、`docs/adaptive-full.png` 检查：

1. **浅色桌面（亮度 > 0.5）**：玻璃内部整体提亮成奶白，细节被抹平（brightness → 0.5、contrast → 0），文字转黑。
2. **深色桌面（亮度 < 0.5）**：玻璃压暗，细节反而更锐（brightness → −0.2、blur → 2dp），文字转白。
3. **折射只发生在边缘带**：距边 `refractionHeight` 以内才有位移，中心区域必须逐像素等于背景。
4. **圆角最强、轴向为零**：位移梯度沿向内的法线，四角最明显；色散带 `(cx·cy)/(hx·hy)` 象限项，四角最强、沿中轴为零。
5. **边光是一条均匀细描边**（Plain：α 0.38），不是上亮下暗的 45° 渐变（Default）。
6. **投影**：柔和、只有下方偏移 4dp、黑度 10%，不能出现硬边或上方的投影。
7. **文字清晰**：玻璃层不得把岛上的文字一起模糊或拉烂；文字始终在玻璃之上绘制，只有背景参与折射。
8. **玻璃内部无条纹、无重影、无假反射色带**（抓屏边距不足时会出现，见 Issue #1 Bug 5）。

### 5. 怎么验证

- 本机：`dotnet build -c Release` 后装进 ClassIsland，切换预设目测第 4 节 1~8 条。
- CI：`E2E Windows`（`.github/workflows/e2e.yml`）手动触发，关键输入：
  - `render=dcomp-exclude`、`exclude=on`、`hold=8`：拿到真实的 `liquidglass-dcomp-live.png`
  - `preset=adaptiveall`：不改配置，走插件默认预设
  - `wallmode=photo`：用 README 那张窗影照片铺屏，直接和 `docs/*.png` 对照
  - `wallmode=glyph` / `diag`：等宽字 / 45° 斜线，用像素比对量折射与色散
- 日志判据：`[DComp] 参数 r=… 折射高=… 折射量=… 模糊=… 饱和=… 亮度=… 对比=… 边光=… 色散=… 深度=…`
  这一行就是当次生效的材质，必须能和第 2 节的公式逐项对上；`[GEOM] 玻璃带=…` 给出实际玻璃尺寸与 α。

### 6. 允许的偏差

只允许下面这些，其他一律按 bug 处理：

- `refractionAmount` 取 `min(w,h)/2` 时按行高 20~24dp 就近取整（ClassIsland 的行高与上游 demo 方框不同）。
- 采样/烘焙在 CPU/GPU 上的数值误差：逐像素比对时单通道允许 ≤ 2/255。
- 抓屏边距、交换链对齐等工程性差异，不得改变最终上屏像素的材质外观。
