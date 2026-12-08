# 更新日志

## 2.0.0（预发布）

边缘观感与 1.3.x 不同——这是把折射方向对齐上游 `Lens.kt` 的结果，不是回归。

### 观感变化

- **折射位移改为定向内侧**：上游 `effects/Lens.kt` 传的是 `setFloatUniform("refractionAmount", -refractionAmount)`，
  即 `refractedCoord = coord + d*grad` 取样点落在形状内部，边角呈放大镜式压缩。我们此前一直按正号代入（向外取样），
  并用「采样放开到整屏」掩盖由此产生的黑边；现在符号、采样范围、色散 coverage 三处一起回到上游语义。
- 折射越界不再发生：采样点永远在岛内，边缘不会再缺色。

### 新增

- **DComp 渲染路径**（`LG_RENDER=dcomp`，默认仍是旧 Skia 烘焙）：桌面抓屏 → GPU 着色 → DirectComposition 交换链提交，
  不再回 CPU 烘焙。
- **逐行透明度**：每行按自身 α 生成玻璃，α<0.02 不生成岛；合并（`IsIslandSeperated=false`）只在可见行之间进行并保留最大 α，
  投影随 α 同步淡出。悬浮淡出时玻璃与文字一起变淡。
- **文字反色与玻璃帧同帧**：`Update` 返回参数版本，交换链 Present 后回写 `PresentedVersion` 并回调 UI 线程，
  文字翻档要等带新参数的玻璃帧真正上屏才生效（50ms 兜底），不会再出现「文字先翻、玻璃后跟一帧」。

### 修复

- DComp 路径的亮度从未被测到（`Luminance` 事件没人订阅、旧路径的 `_frame` 在该路径为空），
  自适应前景/背景恒为 0.5、文字实际上从不反色；改为订阅交换链 8×8 降采样回读（250ms 一次）。

### 工程

- E2E 增加等宽字符壁纸（`wallmode=glyph`）与 45° 斜线壁纸（`wallmode=diag`）、行透明度强制（`opacity`）、
  黑白 2s 交替背景（`flickmode=bw`）与合成亮度阶跃（`fakelum=on`），用于确定性验证折射与文字同帧。
